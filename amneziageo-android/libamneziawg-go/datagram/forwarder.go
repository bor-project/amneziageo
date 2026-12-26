/* SPDX-License-Identifier: MIT
 *
 * Sends the datagrams a direct verdict names past the tunnel, every port of an app from one socket (AmneziaGeo).
 */

package datagram

import (
	"context"
	"encoding/binary"
	"net"
	"net/netip"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
)

// Столько сокет живёт без пакетов.
const Idle = 120 * time.Second

// Самый длинный ответ, который отдаёт сокет.
const maxAnswer = 65507

// Буферы под ответ любой длины: сокет держит такой, пока разбирает один ответ.
var answers = sync.Pool{New: func() any { return new([maxAnswer]byte) }}

// Свой адрес и порт, с которых приложение шлёт датаграммы.
type endpoint struct {
	addr uint32
	port uint16
}

// Открытый наружу сокет одного своего адреса и порта.
type flow struct {
	conn *net.UDPConn
	last atomic.Int64
	key  endpoint
}

// Куда возвращать ответ.
type Writer interface {
	Write(bufs [][]byte, offset int) (int, error)
}

// Отметка, которую сокет проходит до привязки.
type Control = func(network, address string, conn syscall.RawConn) error

// Forwarder уводит датаграммы мимо туннеля и возвращает ответы на них.
type Forwarder struct {
	tun     Writer
	mtu     int
	idle    time.Duration
	control Control

	mu     sync.RWMutex
	flows  map[endpoint]*flow
	closed bool

	pieces gatherer
	ident  atomic.Uint32

	Sent    atomic.Uint64
	Back    atomic.Uint64
	Dropped atomic.Uint64
	Refused atomic.Uint64

	stop    chan struct{}
	changes chan struct{}
	once    sync.Once
}

// New поднимает пересыльщик: ответы вписываются в tun, каждый сокет до отправки проходит отметку.
func New(tun Writer, mtu int, control Control) *Forwarder {
	return start(tun, mtu, control, Idle)
}

// Поднимает пересыльщик с заданным сроком простоя.
func start(tun Writer, mtu int, control Control, idle time.Duration) *Forwarder {
	f := &Forwarder{
		tun:     tun,
		mtu:     mtu,
		idle:    idle,
		control: control,
		flows:   make(map[endpoint]*flow),
		stop:    make(chan struct{}),
		changes: make(chan struct{}, 1),
	}
	f.pieces.wait = cutWait
	go f.sweep()
	return f
}

// Count говорит, сколько сокетов открыто наружу.
func (f *Forwarder) Count() int {
	f.mu.RLock()
	defer f.mu.RUnlock()
	return len(f.flows)
}

// Close закрывает все сокеты и больше не открывает новых.
func (f *Forwarder) Close() {
	f.once.Do(func() {
		close(f.stop)
		f.mu.Lock()
		f.closed = true
		for key, fl := range f.flows {
			fl.conn.Close()
			delete(f.flows, key)
		}
		f.mu.Unlock()
	})
}

// Send отправляет датаграмму со своего защищённого сокета; отказ возвращает пакет вызывающему.
func (f *Forwarder) Send(packet []byte) bool {
	if len(packet) < 20 {
		return false
	}
	ihl := int(packet[0]&0x0f) * 4
	if ihl < 20 || len(packet) < ihl || packet[9] != syscall.IPPROTO_UDP {
		return false
	}
	if Cut(packet) {
		f.piece(packet, ihl)
		return true
	}
	if len(packet) < ihl+8 {
		return false
	}
	f.leave(packet, packet[ihl:])
	return true
}

// Берёт кусок разрезанной датаграммы и отправляет её, когда пришли все.
func (f *Forwarder) piece(packet []byte, ihl int) {
	whole, lost := f.pieces.add(packet, ihl, time.Now().UnixNano())
	f.Dropped.Add(uint64(lost))
	f.changed()
	if whole == nil {
		return
	}
	if len(whole) < 8 {
		f.Dropped.Add(1)
		return
	}
	f.leave(packet, whole)
}

// Отправляет датаграмму адресату пакета: заголовок UDP и то, что за ним.
func (f *Forwarder) leave(packet, datagram []byte) {
	key := endpoint{
		addr: binary.BigEndian.Uint32(packet[12:16]),
		port: binary.BigEndian.Uint16(datagram[0:2]),
	}
	to := netip.AddrPortFrom(netip.AddrFrom4([4]byte(packet[16:20])), binary.BigEndian.Uint16(datagram[2:4]))

	fl := f.lookup(key)
	if fl == nil {
		f.Dropped.Add(1)
		return
	}
	if _, err := fl.conn.WriteToUDPAddrPort(datagram[8:], to); err != nil {
		f.Dropped.Add(1)
		return
	}
	f.Sent.Add(1)
}

// Сокет своего адреса и порта: один на всех адресатов.
func (f *Forwarder) lookup(key endpoint) *flow {
	now := time.Now().UnixNano()
	f.mu.RLock()
	fl, ok := f.flows[key]
	if ok {
		fl.last.Store(now)
	}
	f.mu.RUnlock()
	if ok {
		return fl
	}

	conn, err := f.open()
	if err != nil {
		f.Refused.Add(1)
		return nil
	}

	fl = &flow{conn: conn, key: key}
	fl.last.Store(now)

	f.mu.Lock()
	if existing, ok := f.flows[key]; ok || f.closed {
		f.mu.Unlock()
		conn.Close()
		return existing
	}
	f.flows[key] = fl
	f.mu.Unlock()
	f.changed()

	go f.receive(fl)
	return fl
}

// Сокет наружу проходит отметку до первой отправки, иначе пакет уйдёт обратно в tun.
func (f *Forwarder) open() (*net.UDPConn, error) {
	config := net.ListenConfig{Control: f.control}
	conn, err := config.ListenPacket(context.Background(), "udp4", ":0")
	if err != nil {
		return nil, err
	}
	return conn.(*net.UDPConn), nil
}

// Ответы с любого адреса вписываются обратно в tun как датаграммы своему адресу и порту.
func (f *Forwarder) receive(fl *flow) {
	raw, err := fl.conn.SyscallConn()
	if err != nil {
		f.drop(fl)
		return
	}

	packet := make([]byte, f.mtu)
	var (
		buf    *[maxAnswer]byte
		n      int
		sender *syscall.SockaddrInet4
		failed error
	)
	take := func(fd uintptr) bool {
		buf = answers.Get().(*[maxAnswer]byte)
		n, sender, failed = answerOn(int(fd), buf[:])
		if failed == syscall.EAGAIN {
			answers.Put(buf)
			buf = nil
			return false
		}
		return true
	}
	for {
		if err := raw.Read(take); err != nil || failed != nil {
			if buf != nil {
				answers.Put(buf)
			}
			f.drop(fl)
			return
		}
		fl.last.Store(time.Now().UnixNano())
		if sender != nil && f.back(packet, sender.Addr, uint16(sender.Port), fl.key, buf[:n]) {
			f.Back.Add(1)
		} else {
			f.Dropped.Add(1)
		}
		answers.Put(buf)
		buf = nil
	}
}

// Читает из сокета один ответ и называет приславшего; адрес другого рода остаётся без имени.
func answerOn(fd int, buf []byte) (int, *syscall.SockaddrInet4, error) {
	for {
		n, from, err := syscall.Recvfrom(fd, buf, 0)
		if err == syscall.EINTR {
			continue
		}
		if err != nil {
			return 0, nil, err
		}
		sender, _ := from.(*syscall.SockaddrInet4)
		return n, sender, nil
	}
}

// Вписывает ответ в tun своему адресу и порту, а ответ длиннее tun - кусками.
func (f *Forwarder) back(packet []byte, sender [4]byte, port uint16, to endpoint, payload []byte) bool {
	if 28+len(payload) <= f.mtu {
		size := build(packet, sender, port, to, payload)
		_, err := f.tun.Write([][]byte{packet[:size]}, 0)
		return err == nil
	}

	var head [8]byte
	binary.BigEndian.PutUint16(head[0:2], port)
	binary.BigEndian.PutUint16(head[2:4], to.port)
	binary.BigEndian.PutUint16(head[4:6], uint16(8+len(payload)))
	binary.BigEndian.PutUint16(head[6:8], longChecksum(sender, to.addr, head[:], payload))

	id := uint16(f.ident.Add(1))
	room := (f.mtu - 20) &^ 7
	total := 8 + len(payload)
	for offset := 0; offset < total; offset += room {
		size := min(room, total-offset)
		field := uint16(offset / 8)
		if offset+size < total {
			field |= moreFlag
		}

		packet[0] = 0x45
		packet[1] = 0
		binary.BigEndian.PutUint16(packet[2:4], uint16(20+size))
		binary.BigEndian.PutUint16(packet[4:6], id)
		binary.BigEndian.PutUint16(packet[6:8], field)
		packet[8] = 64
		packet[9] = syscall.IPPROTO_UDP
		binary.BigEndian.PutUint16(packet[10:12], 0)
		copy(packet[12:16], sender[:])
		binary.BigEndian.PutUint32(packet[16:20], to.addr)
		binary.BigEndian.PutUint16(packet[10:12], checksum(packet[:20]))
		if offset == 0 {
			copy(packet[20:28], head[:])
			copy(packet[28:20+size], payload)
		} else {
			copy(packet[20:20+size], payload[offset-8:])
		}

		if _, err := f.tun.Write([][]byte{packet[:20+size]}, 0); err != nil {
			return false
		}
	}
	return true
}

// Закрывает сокет и убирает его из таблицы, если там стоит он.
func (f *Forwarder) drop(fl *flow) {
	f.mu.Lock()
	if f.flows[fl.key] == fl {
		delete(f.flows, fl.key)
		f.changed()
	}
	f.mu.Unlock()
	fl.conn.Close()
}

func (f *Forwarder) changed() {
	select {
	case f.changes <- struct{}{}:
	default:
	}
}

// Закрывает простаивающие сокеты и удаляет просроченные фрагменты.
func (f *Forwarder) sweep() {
	for {
		now := time.Now().UnixNano()
		lost, next := f.pieces.expire(now)
		f.Dropped.Add(uint64(lost))

		f.mu.Lock()
		for key, fl := range f.flows {
			expires := fl.last.Load() + int64(f.idle)
			if expires <= now {
				fl.conn.Close()
				delete(f.flows, key)
			} else if next == 0 || expires < next {
				next = expires
			}
		}
		f.mu.Unlock()

		var timer *time.Timer
		var expired <-chan time.Time
		if next != 0 {
			timer = time.NewTimer(time.Until(time.Unix(0, next)))
			expired = timer.C
		}
		select {
		case <-f.stop:
			if timer != nil {
				timer.Stop()
			}
			return
		case <-f.changes:
		case <-expired:
		}
		if timer != nil {
			timer.Stop()
		}
	}
}

// Собирает датаграмму от отправителя ответа своему адресу и порту.
func build(out []byte, sender [4]byte, port uint16, to endpoint, payload []byte) int {
	total := 28 + len(payload)
	out[0] = 0x45
	out[1] = 0
	binary.BigEndian.PutUint16(out[2:4], uint16(total))
	binary.BigEndian.PutUint16(out[4:6], 0)
	binary.BigEndian.PutUint16(out[6:8], 0)
	out[8] = 64
	out[9] = syscall.IPPROTO_UDP
	binary.BigEndian.PutUint16(out[10:12], 0)
	copy(out[12:16], sender[:])
	binary.BigEndian.PutUint32(out[16:20], to.addr)
	binary.BigEndian.PutUint16(out[10:12], checksum(out[:20]))

	binary.BigEndian.PutUint16(out[20:22], port)
	binary.BigEndian.PutUint16(out[22:24], to.port)
	binary.BigEndian.PutUint16(out[24:26], uint16(8+len(payload)))
	binary.BigEndian.PutUint16(out[26:28], 0)
	copy(out[28:], payload)
	binary.BigEndian.PutUint16(out[26:28], udpChecksum(out[:total]))
	return total
}

func checksum(header []byte) uint16 {
	var sum uint32
	for i := 0; i+1 < len(header); i += 2 {
		sum += uint32(binary.BigEndian.Uint16(header[i : i+2]))
	}
	for sum>>16 != 0 {
		sum = (sum & 0xffff) + (sum >> 16)
	}
	return ^uint16(sum)
}

// Контрольная сумма датаграммы, которая в один пакет не входит: заголовок UDP и содержимое порознь.
func longChecksum(sender [4]byte, to uint32, head, payload []byte) uint16 {
	var sum uint32
	sum += uint32(binary.BigEndian.Uint16(sender[0:2]))
	sum += uint32(binary.BigEndian.Uint16(sender[2:4]))
	sum += to>>16 + to&0xffff
	sum += uint32(syscall.IPPROTO_UDP)
	sum += uint32(len(head) + len(payload))
	for i := 0; i+1 < len(head); i += 2 {
		sum += uint32(binary.BigEndian.Uint16(head[i : i+2]))
	}
	for i := 0; i+1 < len(payload); i += 2 {
		sum += uint32(binary.BigEndian.Uint16(payload[i : i+2]))
	}
	if len(payload)%2 == 1 {
		sum += uint32(payload[len(payload)-1]) << 8
	}
	for sum>>16 != 0 {
		sum = (sum & 0xffff) + (sum >> 16)
	}
	out := ^uint16(sum)
	if out == 0 {
		return 0xffff
	}
	return out
}

// Контрольная сумма датаграммы считается вместе с псевдозаголовком.
func udpChecksum(packet []byte) uint16 {
	udp := packet[20:]
	var sum uint32
	sum += uint32(binary.BigEndian.Uint16(packet[12:14]))
	sum += uint32(binary.BigEndian.Uint16(packet[14:16]))
	sum += uint32(binary.BigEndian.Uint16(packet[16:18]))
	sum += uint32(binary.BigEndian.Uint16(packet[18:20]))
	sum += uint32(syscall.IPPROTO_UDP)
	sum += uint32(len(udp))
	for i := 0; i+1 < len(udp); i += 2 {
		sum += uint32(binary.BigEndian.Uint16(udp[i : i+2]))
	}
	if len(udp)%2 == 1 {
		sum += uint32(udp[len(udp)-1]) << 8
	}
	for sum>>16 != 0 {
		sum = (sum & 0xffff) + (sum >> 16)
	}
	out := ^uint16(sum)
	if out == 0 {
		return 0xffff
	}
	return out
}
