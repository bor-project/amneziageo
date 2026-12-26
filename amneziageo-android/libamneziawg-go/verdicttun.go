//go:build android

/* SPDX-License-Identifier: MIT
 *
 * Verdict layer between the system tun and the engine (AmneziaGeo).
 */

package main

import (
	"encoding/binary"
	"fmt"
	"os"
	"sort"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/amnezia-vpn/amneziawg-go/v3/tun"
	"github.com/bor-project/amneziageo/libamneziawg-go/datagram"
	"github.com/bor-project/amneziageo/libamneziawg-go/owners"
)

// Окно простоя записи по умолчанию.
const defaultVerdictTtl = 300 * time.Second
const maxDirectExclusionTtl = time.Hour

// Записи, которые окно простоя не забирает: самые свежие по последнему касанию. Они же переезжают в следующую
// сессию.
const hotEntries = 2048

// Таймаут ожидания подменяемого tun.
const swapWait = 5 * time.Second

type verdict uint8

const (
	verdictProxy verdict = iota
	verdictDirect
	verdictBlock
)

func (v verdict) String() string {
	switch v {
	case verdictDirect:
		return "direct"
	case verdictBlock:
		return "block"
	}
	return "proxy"
}

// Границы диапазона адресов.
type span struct {
	lo, hi uint32
}

// Диапазоны одной роли, слитые и отсортированные.
type spanSet struct {
	spans []span
}

func newSpanSet(spans []span) *spanSet {
	sort.Slice(spans, func(i, j int) bool {
		if spans[i].lo != spans[j].lo {
			return spans[i].lo < spans[j].lo
		}
		return spans[i].hi < spans[j].hi
	})
	merged := spans[:0]
	for _, s := range spans {
		if n := len(merged); n > 0 && s.lo <= merged[n-1].hi+1 && merged[n-1].hi != ^uint32(0) {
			if s.hi > merged[n-1].hi {
				merged[n-1].hi = s.hi
			}
			continue
		}
		merged = append(merged, s)
	}
	return &spanSet{spans: merged}
}

func (s *spanSet) has(addr uint32) bool {
	if s == nil || len(s.spans) == 0 {
		return false
	}
	i := sort.Search(len(s.spans), func(i int) bool { return s.spans[i].hi >= addr })
	return i < len(s.spans) && s.spans[i].lo <= addr
}

// Роли в порядке старшинства: блок сильнее директа, директ сильнее прокси.
type verdictTable struct {
	block  *spanSet
	direct *spanSet
	proxy  *spanSet
}

func (t *verdictTable) lookup(addr uint32) (verdict, bool) {
	if t == nil {
		return verdictProxy, false
	}
	if t.block.has(addr) {
		return verdictBlock, true
	}
	if t.direct.has(addr) {
		return verdictDirect, true
	}
	if t.proxy.has(addr) {
		return verdictProxy, true
	}
	return verdictProxy, false
}

// Разбирает строки «cidr=роль», по одной на строку.
func parseTable(spec string) *verdictTable {
	var block, direct, proxy []span
	for _, line := range strings.Split(spec, "\n") {
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		eq := strings.LastIndexByte(line, '=')
		if eq < 0 {
			continue
		}
		lo, hi, ok := parseCidr(line[:eq])
		if !ok {
			continue
		}
		switch line[eq+1:] {
		case "block":
			block = append(block, span{lo, hi})
		case "direct":
			direct = append(direct, span{lo, hi})
		case "proxy":
			proxy = append(proxy, span{lo, hi})
		}
	}
	return &verdictTable{
		block:  newSpanSet(block),
		direct: newSpanSet(direct),
		proxy:  newSpanSet(proxy),
	}
}

func parseCidr(text string) (uint32, uint32, bool) {
	slash := strings.IndexByte(text, '/')
	if slash < 0 {
		return 0, 0, false
	}
	addr, ok := parseIPv4(text[:slash])
	if !ok {
		return 0, 0, false
	}
	bits, err := strconv.Atoi(text[slash+1:])
	if err != nil || bits < 0 || bits > 32 {
		return 0, 0, false
	}
	if bits == 0 {
		return 0, ^uint32(0), true
	}
	mask := ^uint32(0) << (32 - bits)
	return addr & mask, (addr & mask) | ^mask, true
}

func parseIPv4(text string) (uint32, bool) {
	parts := strings.Split(text, ".")
	if len(parts) != 4 {
		return 0, false
	}
	var out uint32
	for _, part := range parts {
		n, err := strconv.Atoi(part)
		if err != nil || n < 0 || n > 255 {
			return 0, false
		}
		out = out<<8 | uint32(n)
	}
	return out, true
}

func formatIPv4(addr uint32) string {
	var b [4]byte
	binary.BigEndian.PutUint32(b[:], addr)
	return strconv.Itoa(int(b[0])) + "." + strconv.Itoa(int(b[1])) + "." +
		strconv.Itoa(int(b[2])) + "." + strconv.Itoa(int(b[3]))
}

// Адрес, которого коснулся трафик.
type touch struct {
	last            atomic.Int64
	reportedExpired atomic.Bool
	v               verdict
}

// Что реально используется; запись живёт, пока по ней идёт трафик.
type liveSet struct {
	mu      sync.RWMutex
	items   map[uint32]*touch
	ttl     atomic.Int64
	max     int
	changes chan struct{}
	direct  atomic.Uint64
}

func newLiveSet(ttl time.Duration, max int) *liveSet {
	l := &liveSet{items: make(map[uint32]*touch), max: max, changes: make(chan struct{}, 1)}
	l.ttl.Store(int64(ttl))
	return l
}

// Меняет окно простоя на живом туннеле.
func (l *liveSet) setTtl(ttl time.Duration) {
	l.ttl.Store(int64(ttl))
	l.direct.Add(1)
	l.signal()
}

func (l *liveSet) signal() {
	select {
	case l.changes <- struct{}{}:
	default:
	}
}

// Отметка идёт по каждому пакету, поэтому запись обновляется не чаще раза в секунду.
func (l *liveSet) note(addr uint32, v verdict, nanos int64) {
	l.mu.RLock()
	item, ok := l.items[addr]
	if ok {
		l.refresh(item, nanos)
		l.mu.RUnlock()
		return
	}
	l.mu.RUnlock()

	l.mu.Lock()
	if item, ok = l.items[addr]; ok {
		l.refresh(item, nanos)
	} else {
		if len(l.items) >= l.max {
			l.sweepLocked(nanos)
		}
		item = &touch{v: v}
		item.last.Store(nanos)
		l.items[addr] = item
		if v == verdictDirect {
			l.direct.Add(1)
		}
		if v == verdictDirect || len(l.items) == hotEntries+1 {
			l.signal()
		}
	}
	l.mu.Unlock()
}

func (l *liveSet) refresh(item *touch, nanos int64) {
	for last := item.last.Load(); nanos-last >= int64(time.Second); last = item.last.Load() {
		if !item.last.CompareAndSwap(last, nanos) {
			continue
		}

		if item.v == verdictDirect && (item.reportedExpired.Swap(false) || nanos-last >= l.directTtl()) {
			l.direct.Add(1)
			l.signal()
		}
		return
	}
}

func (l *liveSet) directTtl() int64 {
	return min(l.ttl.Load(), int64(maxDirectExclusionTtl))
}

// Возвращает срок следующей очистки.
func (l *liveSet) sweep(nanos int64) int64 {
	l.mu.Lock()
	defer l.mu.Unlock()
	return l.sweepLocked(nanos)
}

func (l *liveSet) sweepLocked(nanos int64) int64 {
	if len(l.items) <= hotEntries {
		return 0
	}

	ttl := l.ttl.Load()
	floor := l.hotFloorLocked()
	var next int64
	for addr, item := range l.items {
		last := item.last.Load()
		if last >= floor {
			continue
		}

		due := last + ttl
		if due <= nanos {
			delete(l.items, addr)
			if item.v == verdictDirect {
				l.direct.Add(1)
				l.signal()
			}
		} else if next == 0 || due < next {
			next = due
		}
	}
	return next
}

func (l *liveSet) updateTable(table *verdictTable) {
	l.mu.Lock()
	defer l.mu.Unlock()
	for addr, item := range l.items {
		v, listed := table.lookup(addr)
		if !listed || v != item.v {
			delete(l.items, addr)
			if item.v == verdictDirect {
				l.direct.Add(1)
			}
		}
	}
	l.signal()
}

// Касание, ниже которого запись выходит из числа самых свежих.
func (l *liveSet) hotFloorLocked() int64 {
	touches := make([]int64, 0, len(l.items))
	for _, item := range l.items {
		touches = append(touches, item.last.Load())
	}
	sort.Slice(touches, func(i, j int) bool { return touches[i] < touches[j] })
	return touches[len(touches)-hotEntries]
}

// Кладёт запись прошлой сессии; занятый адрес и полная карта её не берут.
func (l *liveSet) take(addr uint32, v verdict, last int64) bool {
	l.mu.Lock()
	defer l.mu.Unlock()
	if _, exists := l.items[addr]; exists || len(l.items) >= l.max {
		return false
	}

	item := &touch{v: v}
	item.last.Store(last)
	l.items[addr] = item
	if v == verdictDirect {
		l.direct.Add(1)
	}
	l.signal()
	return true
}

// Сколько адресов под учётом.
func (l *liveSet) size() int {
	l.mu.RLock()
	defer l.mu.RUnlock()
	return len(l.items)
}

// Строки «адрес роль возраст-в-секундах» для стороны хоста.
func (l *liveSet) snapshot(nanos int64) string {
	l.mu.RLock()
	defer l.mu.RUnlock()
	var out strings.Builder
	ttl := l.directTtl()
	for addr, item := range l.items {
		last := item.last.Load()
		if item.v == verdictDirect && nanos-last >= ttl {
			item.reportedExpired.Store(true)
			last = item.last.Load()
		}

		out.WriteString(formatIPv4(addr))
		out.WriteByte(' ')
		out.WriteString(item.v.String())
		out.WriteByte(' ')
		out.WriteString(strconv.FormatInt(max(0, nanos-last)/int64(time.Second), 10))
		out.WriteByte('\n')
	}
	return out.String()
}

// Стоит между системным tun и движком: ведёт учёт живых адресов и снимает блокированные пакеты.
type verdictTun struct {
	inner   atomic.Pointer[tun.Device]
	events  chan tun.Event
	passing sync.Mutex
	ended   bool
	swapMu  sync.Mutex
	swapped chan struct{}

	mu    sync.RWMutex
	table *verdictTable

	live *liveSet
	fwd  *datagram.Forwarder
	tcp  atomic.Pointer[tcpForwarder]

	protect atomic.Pointer[func(int) bool]
	relay   atomic.Int32
	split   atomic.Bool
	owner   atomic.Pointer[func(uint8, uint32, uint16, uint32, uint16) int]
	owners  owners.Cache
	heads   datagram.Heads

	stop       chan struct{}
	once       sync.Once
	liveNotice atomic.Pointer[func()]

	blocked atomic.Uint64
	passed  atomic.Uint64
	seen    atomic.Uint64
	aside6  atomic.Uint64
	kept6   atomic.Uint64
	unsent  atomic.Uint64
}

func newVerdictTun(inner tun.Device, ttl time.Duration) *verdictTun {
	d := &verdictTun{live: newLiveSet(ttl, 65536), stop: make(chan struct{}), events: make(chan tun.Event, 8)}
	d.inner.Store(&inner)
	d.fwd = newForwarder(d, &d.protect)
	go d.sweeping()
	go d.relayEvents(inner)
	return d
}

// Системный tun, который слой читает прямо сейчас.
func (d *verdictTun) device() tun.Device {
	return *d.inner.Load()
}

// Объявляет подмену tun.
func (d *verdictTun) prepareSwap(on bool) {
	d.swapMu.Lock()
	defer d.swapMu.Unlock()
	if on {
		if d.swapped == nil {
			d.swapped = make(chan struct{})
		}
	} else {
		d.finishSwapLocked()
	}
}

func (d *verdictTun) finishSwapLocked() {
	if d.swapped != nil {
		close(d.swapped)
		d.swapped = nil
	}
}

// Ставит под движок новый системный tun и закрывает прежний.
func (d *verdictTun) swap(next tun.Device) {
	d.swapMu.Lock()
	previous := d.device()
	if previous == next {
		d.finishSwapLocked()
		d.swapMu.Unlock()
		return
	}

	d.inner.Store(&next)
	d.finishSwapLocked()
	d.swapMu.Unlock()
	go d.relayEvents(next)
	previous.Close()
}

// Ждёт обещанный tun.
func (d *verdictTun) awaitSwap(previous tun.Device) bool {
	d.swapMu.Lock()
	if d.device() != previous {
		d.swapMu.Unlock()
		return true
	}

	swapped := d.swapped
	d.swapMu.Unlock()
	if swapped == nil {
		return false
	}

	deadline := time.NewTimer(swapWait)
	defer deadline.Stop()
	select {
	case <-swapped:
	case <-d.stop:
		return false
	case <-deadline.C:
		d.swapMu.Lock()
		if d.swapped == swapped {
			d.finishSwapLocked()
		}
		d.swapMu.Unlock()
	}

	return d.device() != previous
}

// Пробрасывает события системного tun движку.
func (d *verdictTun) relayEvents(from tun.Device) {
	source := from.Events()
	for {
		select {
		case <-d.stop:
			return
		case event, ok := <-source:
			if !ok {
				return
			}

			d.pass(event)
		}
	}
}

// Отдаёт событие движку, пока канал открыт.
func (d *verdictTun) pass(event tun.Event) {
	d.passing.Lock()
	defer d.passing.Unlock()
	if d.ended {
		return
	}

	select {
	case d.events <- event:
	default:
	}
}

// Закрывает канал событий, чтобы движок перестал его читать.
func (d *verdictTun) endEvents() {
	d.passing.Lock()
	defer d.passing.Unlock()
	if !d.ended {
		d.ended = true
		close(d.events)
	}
}

// Задаёт окно простоя учёта адресов.
func (d *verdictTun) setTtl(ttl time.Duration) {
	d.live.setTtl(ttl)
}

// Берёт назад адреса прошлой сессии: строки «адрес роль возраст-в-секундах», как их отдаёт снимок. Роль берётся
// из таблицы, которая стоит сейчас; адрес вне её правил не берётся.
func (d *verdictTun) preload(text string) int {
	nanos := time.Now().UnixNano()
	taken := 0
	for _, line := range strings.Split(text, "\n") {
		if taken >= hotEntries {
			break
		}

		parts := strings.Fields(line)
		if len(parts) != 3 {
			continue
		}

		addr, ok := parseIPv4(parts[0])
		if !ok {
			continue
		}

		age, err := strconv.ParseInt(parts[2], 10, 64)
		if err != nil || age < 0 {
			continue
		}

		d.mu.RLock()
		v, listed := d.table.lookup(addr)
		if listed && d.live.take(addr, v, nanos-age*int64(time.Second)) {
			taken++
		}
		d.mu.RUnlock()
	}
	return taken
}

// Отпускает простаивающие записи по ближайшему сроку.
func (d *verdictTun) sweeping() {
	var sent uint64
	for {
		next := d.live.sweep(time.Now().UnixNano())
		revision := d.live.direct.Load()
		if notice := d.liveNotice.Load(); notice != nil && revision != sent {
			sent = revision
			(*notice)()
		}

		var timer *time.Timer
		var expired <-chan time.Time
		if next != 0 {
			timer = time.NewTimer(time.Until(time.Unix(0, next)))
			expired = timer.C
		}
		select {
		case <-d.stop:
			if timer != nil {
				timer.Stop()
			}
			return
		case <-d.live.changes:
		case <-expired:
		}
		if timer != nil {
			timer.Stop()
		}
	}
}

func (d *verdictTun) watchLive(notice func()) {
	d.liveNotice.Store(&notice)
	d.live.direct.Add(1)
	d.live.signal()
}

// Кто отпускает наш сокет мимо туннеля.
func (d *verdictTun) setProtector(fn func(int) bool) {
	d.protect.Store(&fn)
}

// Протоколы, о владельце которых спрашиваем.
const (
	protoTcp = 6
	protoUdp = 17
)

// Релей, который решает потоки, режим списка и вопрос хосту о том, чьё это соединение.
func (d *verdictTun) setRelay(port int, split bool, owner func(uint8, uint32, uint16, uint32, uint16) int) {
	if owner != nil {
		d.owner.Store(&owner)
	}

	d.relay.Store(int32(port))
	d.split.Store(split)
	d.owners.Clear()
	if fwd := d.tcp.Load(); fwd != nil {
		fwd.setRelay(port)
	}
}

// Куда идёт датаграмма, которую ни одно правило по адресу не назвало: приложение из правил едет туннелем,
// остальные - мимо него, как и потоки того же приложения. Полный туннель не спрашивает: там всё едет туннелем.
func (d *verdictTun) datagram(packet []byte) bool {
	if d.relay.Load() <= 0 || !d.split.Load() || len(packet) < 20 || packet[9] != syscall.IPPROTO_UDP {
		return false
	}

	// Продолжение разрезанной датаграммы портов не несёт и идёт туда же, куда ушло её начало.
	if datagram.Later(packet) {
		aside, _ := d.heads.Went(packet, time.Now().UnixNano())
		return d.counted(aside)
	}

	if len(packet) < 28 {
		return false
	}

	aside := d.whose(packet, protoUdp) == owners.Other
	if datagram.Cut(packet) {
		d.heads.Note(packet, aside, time.Now().UnixNano())
	}

	return d.counted(aside)
}

// Считает датаграмму, отданную владельцу или оставленную туннелю.
func (d *verdictTun) counted(aside bool) bool {
	if aside {
		d.aside6.Add(1)
		return true
	}

	d.kept6.Add(1)
	return false
}

// Отдаёт поток релею, пока тот поднят; наш собственный едет туннелем, иначе он вернулся бы сюда же.
func (d *verdictTun) stream(packet []byte) bool {
	if d.relay.Load() <= 0 || len(packet) < 40 || packet[9] != syscall.IPPROTO_TCP {
		return false
	}

	fwd := d.tcp.Load()
	if fwd == nil || d.ours(packet) {
		return false
	}

	return fwd.send(packet)
}

// Наш ли процесс открыл поток.
func (d *verdictTun) ours(packet []byte) bool {
	return d.whose(packet, protoTcp) == owners.Self
}

// Шлёт ли пакет приложение из правил: такое приложение сильнее правил по адресу.
func (d *verdictTun) named(packet []byte) bool {
	if d.relay.Load() <= 0 || len(packet) < 28 {
		return false
	}

	switch packet[9] {
	case syscall.IPPROTO_TCP:
		return d.whose(packet, protoTcp) == owners.Named
	case syscall.IPPROTO_UDP:
		return d.whose(packet, protoUdp) == owners.Named
	}

	return false
}

// Чьё это соединение, как его называет хост; ответ держится по потоку, пока тот идёт.
func (d *verdictTun) whose(packet []byte, proto uint8) int {
	head := int(packet[0]&0x0f) * 4
	if head < 20 || len(packet) < head+4 {
		return owners.Other
	}

	fn := d.owner.Load()
	if fn == nil {
		return owners.Other
	}

	flow := owners.Flow{
		Proto:   proto,
		Src:     binary.BigEndian.Uint32(packet[12:16]),
		Dst:     binary.BigEndian.Uint32(packet[16:20]),
		SrcPort: binary.BigEndian.Uint16(packet[head : head+2]),
		DstPort: binary.BigEndian.Uint16(packet[head+2 : head+4]),
	}
	return d.owners.Whose(flow, time.Now().UnixNano(), *fn)
}

// Поднимает или гасит свой стек под потоки мимо туннеля.
func (d *verdictTun) setTcpDirect(on bool) error {
	if !on {
		if fwd := d.tcp.Swap(nil); fwd != nil {
			fwd.close()
		}
		return nil
	}

	if d.tcp.Load() != nil {
		return nil
	}

	mtu, err := d.MTU()
	if err != nil || mtu < 576 {
		mtu = defaultTunMtu
	}

	fwd, err := newTcpForwarder(d, mtu, &d.protect)
	if err != nil {
		return err
	}

	fwd.setRelay(int(d.relay.Load()))
	d.tcp.Store(fwd)
	return nil
}

// Умеет ли слой увести протокол мимо туннеля.
func carriable(packet []byte) bool {
	return len(packet) >= 20 && (packet[9] == syscall.IPPROTO_TCP || packet[9] == syscall.IPPROTO_UDP)
}

// Уводит пакет мимо туннеля своим сокетом; отказ оставляет его туннелю.
func (d *verdictTun) aside(packet []byte) bool {
	if len(packet) >= 20 && packet[9] == syscall.IPPROTO_TCP {
		if fwd := d.tcp.Load(); fwd != nil {
			return fwd.send(packet)
		}

		return false
	}

	return d.fwd.Send(packet)
}

// Счётчики слоя вердиктов, форвардера и стека потоков.
func (d *verdictTun) stats() string {
	streams := "streams off"
	if fwd := d.tcp.Load(); fwd != nil {
		streams = fwd.stats()
	}

	return fmt.Sprintf(
		"named %d, blocked %d, direct %d, not carried %d, sent %d, answered %d, dropped %d, refused %d, "+
			"%d flow(s), %d live; datagram(s) %d off the tunnel by owner, %d kept on it; %s",
		d.seen.Load(), d.blocked.Load(), d.passed.Load(), d.unsent.Load(),
		d.fwd.Sent.Load(), d.fwd.Back.Load(), d.fwd.Dropped.Load(), d.fwd.Refused.Load(),
		d.fwd.Count(), d.live.size(), d.aside6.Load(), d.kept6.Load(), streams)
}

// Что реально используется прямо сейчас.
func (d *verdictTun) snapshot() string {
	return d.live.snapshot(time.Now().UnixNano())
}

func (d *verdictTun) setTable(table *verdictTable) {
	d.mu.Lock()
	d.table = table
	d.live.updateTable(table)
	d.mu.Unlock()
}

func (d *verdictTun) noteVerdict(addr uint32, nanos int64) (verdict, bool) {
	d.mu.RLock()
	v, listed := d.table.lookup(addr)
	if listed {
		d.live.note(addr, v, nanos)
	}
	d.mu.RUnlock()
	return v, listed
}

func (d *verdictTun) Read(bufs [][]byte, sizes []int, offset int) (int, error) {
	inner := d.device()
	n, err := inner.Read(bufs, sizes, offset)
	for err != nil && d.awaitSwap(inner) {
		inner = d.device()
		n, err = inner.Read(bufs, sizes, offset)
	}

	if n == 0 || err != nil {
		return n, err
	}
	nanos := time.Now().UnixNano()
	kept := 0
	for i := 0; i < n; i++ {
		if addr, ok := destinationIPv4(bufs[i][offset : offset+sizes[i]]); ok {
			v, named := d.noteVerdict(addr, nanos)
			d.seen.Add(1)
			switch v {
			case verdictBlock:
				// Приложение из правил сильнее блока по адресу: его поток решает релей, датаграмма едет туннелем.
				packet := bufs[i][offset : offset+sizes[i]]
				if !d.named(packet) {
					d.blocked.Add(1)
					continue
				}

				if d.stream(packet) {
					d.passed.Add(1)
					continue
				}
			case verdictDirect:
				// Поток решается в релее, если тот поднят; иначе датаграмма и поток уходят со своих
				// защищённых сокетов. Датаграмма приложения из правил едет туннелем.
				packet := bufs[i][offset : offset+sizes[i]]
				if d.stream(packet) || (!d.named(packet) && d.aside(packet)) {
					d.passed.Add(1)
					continue
				}

				// Протокол, которым увести нечем, туннелем вместо прямого пути не едет.
				if !carriable(packet) {
					d.unsent.Add(1)
					continue
				}
			default:
				// Поток решает релей, датаграмму к адресу без правила - её владелец.
				packet := bufs[i][offset : offset+sizes[i]]
				if d.stream(packet) || (!named && d.datagram(packet) && d.aside(packet)) {
					d.passed.Add(1)
					continue
				}
			}
		}
		if kept != i {
			bufs[kept], bufs[i] = bufs[i], bufs[kept]
			sizes[kept] = sizes[i]
		}
		kept++
	}
	return kept, nil
}

func (d *verdictTun) Write(bufs [][]byte, offset int) (int, error) {
	return d.device().Write(bufs, offset)
}

func (d *verdictTun) File() *os.File           { return d.device().File() }
func (d *verdictTun) MTU() (int, error)        { return d.device().MTU() }
func (d *verdictTun) Name() (string, error)    { return d.device().Name() }
func (d *verdictTun) Events() <-chan tun.Event { return d.events }
func (d *verdictTun) Close() error {
	d.once.Do(func() { close(d.stop) })
	d.endEvents()
	if fwd := d.tcp.Swap(nil); fwd != nil {
		fwd.close()
	}

	d.fwd.Close()
	return d.device().Close()
}
func (d *verdictTun) BatchSize() int { return d.device().BatchSize() }

// Адрес назначения пакета IPv4; остальному трафику вердикт не ставится.
func destinationIPv4(packet []byte) (uint32, bool) {
	if len(packet) < 20 || packet[0]>>4 != 4 {
		return 0, false
	}
	return binary.BigEndian.Uint32(packet[16:20]), true
}
