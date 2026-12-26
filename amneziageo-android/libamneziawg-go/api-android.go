//go:build android

/* SPDX-License-Identifier: MIT
 *
 * c-shared entry points for the Android VpnService host (AmneziaGeo).
 */

package main

/*
#include <stdlib.h>
#include <android/log.h>
#cgo LDFLAGS: -llog

// Хост защищает наш сокет от туннеля; возвращает ненулевое при успехе.
typedef int (*ag_protect_fn)(int fd);

static int ag_call_protect(ag_protect_fn fn, int fd) { return fn(fd); }

typedef void (*ag_live_fn)(int handle);
static void ag_call_live(ag_live_fn fn, int handle) { fn(handle); }

// Хост называет владельца потока: 1 - наш собственный процесс, 2 - приложение из правил, 0 - остальные.
typedef int (*ag_owner_fn)(int proto, unsigned int src, unsigned short srcPort, unsigned int dst, unsigned short dstPort);

static int ag_call_owner(ag_owner_fn fn, int proto, unsigned int src, unsigned short srcPort, unsigned int dst, unsigned short dstPort) {
	return fn(proto, src, srcPort, dst, dstPort);
}
*/
import "C"

import (
	"fmt"
	"os"
	"runtime"
	"runtime/debug"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"github.com/amnezia-vpn/amneziawg-go/v3/conn"
	"github.com/amnezia-vpn/amneziawg-go/v3/device"
	"github.com/amnezia-vpn/amneziawg-go/v3/tun"
	"github.com/bor-project/amneziageo/libamneziawg-go/probe"
	"github.com/bor-project/amneziageo/libamneziawg-go/procs"
	"github.com/bor-project/amneziageo/libamneziawg-go/protect"
	"github.com/bor-project/amneziageo/libamneziawg-go/renew"
)

const logTag = "amneziawg-go"

// Список ядер устройства, каким его называет система.
const coresList = "/sys/devices/system/cpu/possible"

// Движок, слой вердиктов под ним, привязка его сокетов и ключи его пиров.
type tunnel struct {
	dev      *device.Device
	tun      *verdictTun
	bind     *protect.Bind
	peers    []device.NoisePublicKey
	activity *peerActivity
}

type peerActivity struct {
	seen atomic.Bool
	tell atomic.Pointer[func()]
}

func (a *peerActivity) received() {
	a.seen.Store(true)
	if tell := a.tell.Load(); tell != nil {
		(*tell)()
	}
}

var (
	tunnelHandles sync.Map
	nextHandle    atomic.Int32
	logTagText    = C.CString(logTag)
)

func androidLog(prio C.int, tag *C.char, message string) {
	cmessage := C.CString(message)
	C.__android_log_write(prio, tag, cmessage)
	C.free(unsafe.Pointer(cmessage))
}

func warnXHttpPressure(message string) {
	androidLog(C.ANDROID_LOG_WARN, logTagText, message)
}

func newAndroidLogger(level int, activity *peerActivity) *device.Logger {
	tag := logTagText
	logger := &device.Logger{Verbosef: device.DiscardLogf, Errorf: device.DiscardLogf}
	if activity != nil || level >= device.LogLevelVerbose {
		logger.Verbosef = func(format string, args ...any) {
			if activity != nil && probe.HandshakeActivity(format) {
				activity.received()
			}
			if level >= device.LogLevelVerbose {
				androidLog(C.ANDROID_LOG_DEBUG, tag, fmt.Sprintf(format, args...))
			}
		}
	}
	if level >= device.LogLevelError {
		logger.Errorf = func(format string, args ...any) {
			androidLog(C.ANDROID_LOG_ERROR, tag, fmt.Sprintf(format, args...))
		}
	}
	return logger
}

// Ядра устройства по списку системы, а без него по счёту рантайма.
func deviceCores() int {
	if list, err := os.ReadFile(coresList); err == nil {
		if cores, ok := procs.Cores(string(list)); ok {
			return cores
		}
	}
	return runtime.NumCPU()
}

// Оставляет движку столько процессоров рантайма, сколько положено устройству.
func settleProcs() {
	cores := deviceCores()
	if take := procs.For(cores); take > 0 {
		runtime.GOMAXPROCS(take)
	}

	androidLog(C.ANDROID_LOG_INFO, logTagText,
		fmt.Sprintf("the device has %d core(s), the engine runs on %d processor(s) of the runtime", cores, runtime.GOMAXPROCS(0)))
}

//export wgTurnOn
func wgTurnOn(settings *C.char, tunFd int32, logLevel int32, fn C.ag_protect_fn) int32 {
	activity := &peerActivity{}
	logger := newAndroidLogger(int(logLevel), activity)
	settleProcs()

	tunDevice, _, err := tun.CreateUnmonitoredTUNFromFD(int(tunFd))
	if err != nil {
		logger.Errorf("Failed to create TUN from fd: %v", err)
		return -1
	}

	excuse := func(fd int) bool {
		return C.ag_call_protect(fn, C.int(fd)) != 0
	}
	verdictDevice := newVerdictTun(tunDevice, defaultVerdictTtl)
	verdictDevice.setProtector(excuse)
	bind := protect.New(conn.NewDefaultBind(), excuse)
	dev := device.NewDevice(verdictDevice, bind, logger)

	text := C.GoString(settings)
	if err := dev.IpcSet(text); err != nil {
		logger.Errorf("Failed to apply UAPI settings: %v", err)
		dev.Close()
		return -1
	}

	if err := dev.Up(); err != nil {
		logger.Errorf("Failed to bring device up: %v", err)
		dev.Close()
		return -1
	}

	if !bind.Protected() {
		logger.Errorf("The host did not excuse the sockets of the engine from the tunnel")
	}

	handle := nextHandle.Add(1) - 1
	tunnelHandles.Store(handle, &tunnel{dev: dev, tun: verdictDevice, bind: bind, peers: renew.Peers(text), activity: activity})
	logger.Verbosef("Tunnel %d started", handle)
	return handle
}

//export wgTurnOff
func wgTurnOff(handle int32) {
	value, ok := tunnelHandles.LoadAndDelete(handle)
	if ok {
		value.(*tunnel).dev.Close()
	}
}

func readTunnel(handle int32) (*tunnel, bool) {
	value, ok := tunnelHandles.Load(handle)
	if !ok {
		return nil, false
	}
	return value.(*tunnel), true
}

//export wgGetConfig
func wgGetConfig(handle int32) *C.char {
	t, ok := readTunnel(handle)
	if !ok {
		return nil
	}
	settings, err := t.dev.IpcGet()
	if err != nil {
		return nil
	}
	return C.CString(settings)
}

// Сбрасывает ключи сеанса пиров и говорит, скольких движок знает.
//
//export wgRenew
func wgRenew(handle int32) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}
	return int32(renew.Sessions(t.dev, t.peers))
}

// Переводит сокет движка на другой порт источника и отпускает его мимо туннеля.
//
//export wgRebind
func wgRebind(handle int32) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}
	if err := t.dev.IpcSet("listen_port=0\n"); err != nil {
		return -1
	}
	if !t.bind.Protected() {
		return -1
	}
	t.dev.SendKeepalivesToPeersWithCurrentKeypair()
	return 0
}

//export wgSetVerdicts
func wgSetVerdicts(handle int32, spec *C.char) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}
	t.tun.setTable(parseTable(C.GoString(spec)))
	return 0
}

//export wgPrepareSwap
func wgPrepareSwap(handle int32, on int32) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}

	t.tun.prepareSwap(on != 0)
	return 0
}

//export wgSwapTun
func wgSwapTun(handle int32, tunFd int32) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}

	next, _, err := tun.CreateUnmonitoredTUNFromFD(int(tunFd))
	if err != nil {
		return -1
	}

	t.tun.swap(next)
	return 0
}

//export wgSetVerdictTtl
func wgSetVerdictTtl(handle int32, seconds int32) int32 {
	t, ok := readTunnel(handle)
	if !ok || seconds < 1 {
		return -1
	}
	t.tun.setTtl(time.Duration(seconds) * time.Second)
	return 0
}

//export wgTunnelStats
func wgTunnelStats(handle int32) *C.char {
	t, ok := readTunnel(handle)
	if !ok {
		return nil
	}
	return C.CString(t.tun.stats())
}

// Что держит рантайм движка: байты в работе, свободные при себе, отданные системе и взятые у неё, горутины и сборки.
//
//export wgMemory
func wgMemory() *C.char {
	var m runtime.MemStats
	runtime.ReadMemStats(&m)
	return C.CString(fmt.Sprintf("%d %d %d %d %d %d",
		m.HeapInuse, m.HeapIdle-m.HeapReleased, m.HeapReleased, m.Sys, runtime.NumGoroutine(), m.NumGC))
}

// Собирает мусор и отдаёт свободную память системе.
//
//export wgReturnMemory
func wgReturnMemory() {
	debug.FreeOSMemory()
}

//export wgSetRelay
func wgSetRelay(handle int32, port int32, split int32, fn C.ag_owner_fn) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}

	if port <= 0 {
		t.tun.setRelay(0, false, nil)
		return 0
	}

	t.tun.setRelay(int(port), split != 0, func(proto uint8, src uint32, srcPort uint16, dst uint32, dstPort uint16) int {
		return int(C.ag_call_owner(fn, C.int(proto), C.uint(src), C.ushort(srcPort), C.uint(dst), C.ushort(dstPort)))
	})
	return 0
}

//export wgSetTcpDirect
func wgSetTcpDirect(handle int32, enable int32) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}
	if err := t.tun.setTcpDirect(enable != 0); err != nil {
		return -1
	}
	return 0
}

//export wgWatchPeerActivity
func wgWatchPeerActivity(handle int32, fn C.ag_live_fn) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}
	if fn == nil {
		t.activity.tell.Store(nil)
		return 0
	}

	tell := func() { C.ag_call_live(fn, C.int(handle)) }
	t.activity.tell.Store(&tell)
	if t.activity.seen.Load() {
		tell()
	}
	return 0
}

//export wgWatchLiveAddresses
func wgWatchLiveAddresses(handle int32, fn C.ag_live_fn) int32 {
	t, ok := readTunnel(handle)
	if !ok || fn == nil {
		return -1
	}

	t.tun.watchLive(func() { C.ag_call_live(fn, C.int(handle)) })
	return 0
}

//export wgLiveAddresses
func wgLiveAddresses(handle int32) *C.char {
	t, ok := readTunnel(handle)
	if !ok {
		return nil
	}
	return C.CString(t.tun.snapshot())
}

//export wgPreloadLive
func wgPreloadLive(handle int32, text *C.char) int32 {
	t, ok := readTunnel(handle)
	if !ok {
		return -1
	}
	return int32(t.tun.preload(C.GoString(text)))
}

// Спрашивает сервер рукопожатием на движке без tun: 1 - ответил, 0 - молчит, -1 - движок не поднялся.
//
//export wgProbe
func wgProbe(settings *C.char, fn C.ag_protect_fn, waitMs int32, logLevel int32) int32 {
	logger := newAndroidLogger(int(logLevel), nil)
	return int32(probe.Run(C.GoString(settings), func(dev *device.Device) {
		bind, ok := dev.Bind().(*conn.StdNetBind)
		if !ok {
			return
		}
		if fd, err := bind.PeekLookAtSocketFd4(); err == nil {
			C.ag_call_protect(fn, C.int(fd))
		}
		if fd, err := bind.PeekLookAtSocketFd6(); err == nil {
			C.ag_call_protect(fn, C.int(fd))
		}
	}, time.Duration(waitMs)*time.Millisecond, logger))
}

// c-shared requires a main function; it is never invoked.
func main() {}
