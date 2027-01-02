package main

/*
#include <stdint.h>
typedef int32_t (*gateway_accept)(uintptr_t, int32_t, uint32_t, uint16_t, uint32_t, uint16_t);
typedef int32_t (*gateway_open)(uintptr_t, uint64_t, int32_t, uint32_t, uint16_t, uint32_t, uint16_t);
typedef void (*gateway_complete)(uintptr_t, int32_t, uint32_t, uint16_t);
typedef void (*gateway_log)(uintptr_t, int32_t, const char*, int32_t);

static inline int32_t accept_flow(gateway_accept f, uintptr_t state, int32_t protocol, uint32_t src_ip, uint16_t src_port, uint32_t dst_ip, uint16_t dst_port) {
	return f(state, protocol, src_ip, src_port, dst_ip, dst_port);
}
static inline int32_t open_flow(gateway_open f, uintptr_t state, uint64_t id, int32_t protocol, uint32_t src_ip, uint16_t src_port, uint32_t dst_ip, uint16_t dst_port) {
	return f(state, id, protocol, src_ip, src_port, dst_ip, dst_port);
}
static inline void complete_io(gateway_complete f, uintptr_t state, int32_t length, uint32_t ip, uint16_t port) {
	f(state, length, ip, port);
}
static inline void log_message(gateway_log f, uintptr_t state, int32_t level, const char *line, int32_t n) {
	f(state, level, line, n);
}
*/
import "C"

import (
	"context"
	"encoding/binary"
	"fmt"
	"net"
	"net/netip"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	tun "github.com/sagernet/sing-tun"
	"github.com/sagernet/sing/common/buf"
	"github.com/sagernet/sing/common/control"
	M "github.com/sagernet/sing/common/metadata"
	N "github.com/sagernet/sing/common/network"
)

const (
	tcp = 6
	udp = 17
)

var (
	nextID   atomic.Uint64
	gateways sync.Map
	flows    sync.Map
)

type gateway struct {
	state   C.uintptr_t
	accept  C.gateway_accept
	open    C.gateway_open
	log     C.gateway_log
	cancel  context.CancelFunc
	network tun.NetworkUpdateMonitor
	monitor tun.DefaultInterfaceMonitor
	device  tun.Tun
	stack   tun.Stack

	mu        sync.Mutex
	closed    bool
	flows     map[uint64]*flow
	accepting sync.WaitGroup
}

type flow struct {
	id           uint64
	gateway      *gateway
	stream       net.Conn
	packets      N.PacketConn
	closeHandler N.CloseHandlerFunc
}

func main() {}

//export GatewayStart
func GatewayStart(name, address, routes, excluded *C.char, mtu C.uint32_t,
	state C.uintptr_t, accept C.gateway_accept, open C.gateway_open, log C.gateway_log) C.uint64_t {
	ctx, cancel := context.WithCancel(context.Background())
	g := &gateway{state: state, accept: accept, open: open, log: log, cancel: cancel, flows: make(map[uint64]*flow)}
	err := g.start(ctx, C.GoString(name), C.GoString(address), C.GoString(routes), C.GoString(excluded), uint32(mtu))
	if err != nil {
		g.Error(err)
		g.close()
		return 0
	}

	id := nextID.Add(1)
	gateways.Store(id, g)
	return C.uint64_t(id)
}

//export GatewayStop
func GatewayStop(id C.uint64_t) {
	value, ok := gateways.LoadAndDelete(uint64(id))
	if ok {
		value.(*gateway).close()
	}
}

//export GatewayCloseFlow
func GatewayCloseFlow(id C.uint64_t) {
	value, ok := flows.LoadAndDelete(uint64(id))
	if !ok {
		return
	}

	f := value.(*flow)
	f.gateway.mu.Lock()
	delete(f.gateway.flows, f.id)
	f.gateway.mu.Unlock()
	f.close()
}

//export GatewayRead
func GatewayRead(id C.uint64_t, data *C.char, capacity C.int32_t, request C.uintptr_t, done C.gateway_complete) C.int32_t {
	value, ok := flows.Load(uint64(id))
	if !ok {
		return 0
	}

	f := value.(*flow)
	target := unsafe.Slice((*byte)(unsafe.Pointer(data)), int(capacity))
	go func() {
		if f.stream != nil {
			count, _ := f.stream.Read(target)
			C.complete_io(done, request, C.int32_t(count), 0, 0)
			return
		}

		packet := buf.With(target)
		destination, err := f.packets.ReadPacket(packet)
		address, valid := ipv4(destination.Addr)
		if err != nil || !valid {
			C.complete_io(done, request, -1, 0, 0)
			return
		}

		C.complete_io(done, request, C.int32_t(packet.Len()), address, C.uint16_t(destination.Port))
	}()
	return 1
}

//export GatewayWrite
func GatewayWrite(id C.uint64_t, data *C.char, length C.int32_t, address C.uint32_t,
	port C.uint16_t, request C.uintptr_t, done C.gateway_complete) C.int32_t {
	value, ok := flows.Load(uint64(id))
	if !ok {
		return 0
	}

	f := value.(*flow)
	payload := unsafe.Slice((*byte)(unsafe.Pointer(data)), int(length))
	go func() {
		if f.stream != nil {
			count, err := f.stream.Write(payload)
			if err != nil || count != len(payload) {
				C.complete_io(done, request, -1, 0, 0)
				return
			}

			C.complete_io(done, request, length, 0, 0)
			return
		}

		var octets [4]byte
		binary.BigEndian.PutUint32(octets[:], uint32(address))
		source := M.SocksaddrFrom(netip.AddrFrom4(octets), uint16(port))
		packet := buf.As(payload)
		if err := f.packets.WritePacket(packet, source); err != nil {
			C.complete_io(done, request, -1, 0, 0)
			return
		}

		C.complete_io(done, request, length, 0, 0)
	}()
	return 1
}

func (g *gateway) start(ctx context.Context, name, address, routes, excluded string, mtu uint32) error {
	prefix, err := netip.ParsePrefix(address)
	if err != nil || !prefix.Addr().Is4() {
		return fmt.Errorf("invalid gateway IPv4 address: %s", address)
	}

	included, err := prefixes(routes)
	if err != nil {
		return err
	}
	exclusions, err := prefixes(excluded)
	if err != nil {
		return err
	}

	finder := control.NewDefaultInterfaceFinder()
	g.network, err = tun.NewNetworkUpdateMonitor(g)
	if err != nil {
		return fmt.Errorf("watch adapters: %w", err)
	}

	g.monitor, err = tun.NewDefaultInterfaceMonitor(g.network, g, tun.DefaultInterfaceMonitorOptions{InterfaceFinder: finder})
	if err != nil {
		return fmt.Errorf("watch the default route: %w", err)
	}
	if err = g.network.Start(); err != nil {
		return fmt.Errorf("watch adapters: %w", err)
	}
	if err = g.monitor.Start(); err != nil {
		return fmt.Errorf("watch the default route: %w", err)
	}

	options := tun.Options{
		Name:                     name,
		MTU:                      mtu,
		Inet4Address:             []netip.Prefix{prefix},
		Inet4RouteAddress:        included,
		Inet4RouteExcludeAddress: exclusions,
		AutoRoute:                true,
		DNSMode:                  tun.DNSModeDisabled,
		Logger:                   g,
		InterfaceFinder:          finder,
		InterfaceMonitor:         g.monitor,
	}
	g.device, err = tun.New(options)
	if err != nil {
		return fmt.Errorf("raise the adapter: %w", err)
	}
	if err = g.device.Start(); err != nil {
		return fmt.Errorf("start the adapter: %w", err)
	}

	g.stack, err = tun.NewStack("gvisor", tun.StackOptions{
		Context:         ctx,
		Tun:             g.device,
		TunOptions:      options,
		UDPTimeout:      5 * time.Minute,
		ICMPTimeout:     30 * time.Second,
		Handler:         g,
		Logger:          g,
		InterfaceFinder: finder,
	})
	if err != nil {
		return fmt.Errorf("build the stack: %w", err)
	}
	if err = g.stack.Start(); err != nil {
		return fmt.Errorf("start the stack: %w", err)
	}
	return nil
}

func prefixes(raw string) ([]netip.Prefix, error) {
	var result []netip.Prefix
	for _, item := range strings.Split(raw, ",") {
		item = strings.TrimSpace(item)
		if item == "" {
			continue
		}
		prefix, err := netip.ParsePrefix(item)
		if err != nil || !prefix.Addr().Is4() {
			return nil, fmt.Errorf("invalid gateway IPv4 prefix: %s", item)
		}
		result = append(result, prefix)
	}
	return result, nil
}

func (g *gateway) close() {
	g.mu.Lock()
	g.closed = true
	ids := make([]uint64, 0, len(g.flows))
	for id := range g.flows {
		ids = append(ids, id)
	}
	g.mu.Unlock()

	g.cancel()
	for _, id := range ids {
		GatewayCloseFlow(C.uint64_t(id))
	}
	if g.stack != nil {
		g.stack.Close()
	}
	if g.device != nil {
		g.device.Close()
	}
	if g.monitor != nil {
		g.monitor.Close()
	}
	if g.network != nil {
		g.network.Close()
	}
	g.accepting.Wait()
}

func ipv4(ip netip.Addr) (C.uint32_t, bool) {
	ip = ip.Unmap()
	if !ip.Is4() {
		return 0, false
	}
	octets := ip.As4()
	return C.uint32_t(binary.BigEndian.Uint32(octets[:])), true
}

func (g *gateway) enter() bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	if g.closed {
		return false
	}
	g.accepting.Add(1)
	return true
}

func (g *gateway) JudgeFlow(network uint8, source, destination netip.AddrPort, _ []byte) tun.FlowVerdict {
	if network != tcp && network != udp {
		return tun.FlowVerdict{Action: tun.ActionAccept}
	}

	src, validSource := ipv4(source.Addr())
	dst, validDestination := ipv4(destination.Addr())
	if !validSource || !validDestination || !g.enter() {
		return tun.FlowVerdict{Action: tun.ActionDrop}
	}
	defer g.accepting.Done()
	if C.accept_flow(g.accept, g.state, C.int32_t(network), src, C.uint16_t(source.Port()), dst, C.uint16_t(destination.Port())) == 0 {
		return tun.FlowVerdict{Action: tun.ActionDrop}
	}
	return tun.FlowVerdict{Action: tun.ActionAccept}
}

func (*gateway) NewDNSPacket([]byte, M.Socksaddr, M.Socksaddr, N.PacketWriter) {
}

func (g *gateway) NewConnectionEx(_ context.Context, conn net.Conn, source, destination M.Socksaddr, onClose N.CloseHandlerFunc) {
	g.add(&flow{stream: conn, closeHandler: onClose}, tcp, source, destination)
}
func (g *gateway) NewPacketConnectionEx(_ context.Context, conn N.PacketConn, source, destination M.Socksaddr, onClose N.CloseHandlerFunc) {
	g.add(&flow{packets: conn, closeHandler: onClose}, udp, source, destination)
}

func (g *gateway) add(f *flow, protocol C.int32_t, source, destination M.Socksaddr) {
	src, validSource := ipv4(source.Addr)
	dst, validDestination := ipv4(destination.Addr)
	g.mu.Lock()
	if g.closed || !validSource || !validDestination {
		g.mu.Unlock()
		f.close()
		return
	}
	g.accepting.Add(1)
	f.id = nextID.Add(1)
	f.gateway = g
	g.flows[f.id] = f
	flows.Store(f.id, f)
	g.mu.Unlock()
	defer g.accepting.Done()

	if C.open_flow(g.open, g.state, C.uint64_t(f.id), protocol, src, C.uint16_t(source.Port), dst, C.uint16_t(destination.Port)) == 0 {
		GatewayCloseFlow(C.uint64_t(f.id))
	}
}

func (f *flow) close() {
	if f.stream != nil {
		f.stream.Close()
	} else {
		f.packets.Close()
	}
	if f.closeHandler != nil {
		f.closeHandler(nil)
	}
}

func (g *gateway) message(level C.int32_t, args ...any) {
	if !g.enter() {
		return
	}
	defer g.accepting.Done()
	message := fmt.Sprint(args...)
	if message != "" {
		data := (*C.char)(unsafe.Pointer(unsafe.StringData(message)))
		C.log_message(g.log, g.state, level, data, C.int32_t(len(message)))
	}
}

func (g *gateway) Trace(args ...any) {}
func (g *gateway) Debug(args ...any) { g.message(0, args...) }
func (g *gateway) Info(args ...any)  { g.message(0, args...) }
func (g *gateway) Warn(args ...any)  { g.message(1, args...) }
func (g *gateway) Error(args ...any) { g.message(1, args...) }
func (g *gateway) Fatal(args ...any) { g.message(1, args...) }
func (g *gateway) Panic(args ...any) { g.message(1, args...) }
