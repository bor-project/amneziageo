package main

import (
	"bytes"
	"context"
	"io"
	"net"
	"net/netip"
	"strings"
	"testing"
	"time"

	tun "github.com/sagernet/sing-tun"
	M "github.com/sagernet/sing/common/metadata"
	N "github.com/sagernet/sing/common/network"
)

func testGateway(t *testing.T, flag string, named bool, out io.Writer) *handler {
	t.Helper()
	t.Setenv("AMNEZIAGEO_HOTSPOT_GUARD", flag)
	log := newLog(out)
	adapter := netip.MustParsePrefix("172.31.72.1/24")
	return &handler{named: named, guard: newHotspotGuard(named, adapter, log), log: log}
}

type recordedGreeting struct {
	net.Conn
	header bytes.Buffer
	reply  bytes.Reader
}

func (c *recordedGreeting) Read(b []byte) (int, error) { return c.reply.Read(b) }

func (c *recordedGreeting) Write(b []byte) (int, error) {
	return c.header.Write(b)
}

func TestHotspotSourceFraming(t *testing.T) {
	source := M.ParseSocksaddr("192.0.2.11:4660")
	destination := M.ParseSocksaddr("198.18.1.9:443")
	payload := []byte{1, 2, 3}
	prefix := []byte{'A', 'G', 'S', 'R', 192, 0, 2, 11, 0x12, 0x34}
	plain := []byte{0, 0, 0, 1, 198, 18, 1, 9, 1, 187, 1, 2, 3}
	for _, test := range []struct {
		name, flag                string
		named, guarded, tcpSource bool
	}{
		{"disabled", "", false, false, false},
		{"other value", "true", false, false, false},
		{"guarded", "1", false, true, true},
		{"named", "", true, false, true},
		{"named with flag", "1", true, false, true},
	} {
		t.Run(test.name, func(t *testing.T) {
			h := testGateway(t, test.flag, test.named, io.Discard)
			if (h.guard != nil) != test.guarded {
				t.Fatal("unexpected guard mode")
			}
			wantUDP := plain
			if test.guarded {
				wantUDP = append(prefix, plain...)
			}
			if got := h.packDatagram(source, destination, payload); !bytes.Equal(got, wantUDP) {
				t.Fatalf("unexpected UDP frame %x", got)
			}
			conn := new(recordedGreeting)
			if pair := h.source(source); pair.IsValid() {
				if err := named(conn, pair, destination); err != nil {
					t.Fatal(err)
				}
			}
			var wantTCP []byte
			if test.tcpSource {
				wantTCP = append(prefix, 198, 18, 1, 9, 1, 187)
			}
			if !bytes.Equal(conn.header.Bytes(), wantTCP) {
				t.Fatalf("unexpected TCP header %x", conn.header.Bytes())
			}
		})
	}
	peer, data, err := unpackDatagram(plain)
	if err != nil || peer != destination || !bytes.Equal(data, payload) {
		t.Fatalf("unexpected reply %v %x %v", peer, data, err)
	}
}

func TestGuardedHotspotSharesUDPRelay(t *testing.T) {
	h := testGateway(t, "1", false, io.Discard)
	control, other := net.Pipe()
	defer control.Close()
	defer other.Close()
	h.control = control
	h.relay = M.ParseSocksaddr("127.0.0.1:23456")
	relay, private, err := h.relayFor(M.ParseSocksaddr("192.0.2.1:3456"))
	if err != nil || private != nil || relay != h.relay {
		t.Fatalf("expected shared relay, got %v %v %v", relay, private, err)
	}
}

func TestGuardRejectsOnlyOwnHop(t *testing.T) {
	source := M.ParseSocksaddr("192.0.2.1:1234")
	hop := M.ParseSocksaddr("172.31.72.2:53")
	for _, h := range []*handler{
		testGateway(t, "", false, io.Discard),
		testGateway(t, "1", true, io.Discard),
		testGateway(t, "1", false, io.Discard),
	} {
		for _, network := range []string{N.NetworkTCP, N.NetworkUDP} {
			_, err := h.PrepareConnection(network, source, hop, nil, 0)
			if (err == tun.ErrDrop) != (h.guard != nil) {
				t.Fatalf("unexpected hop decision for %s: %v", network, err)
			}
		}
		if h.guard != nil && len(h.guard.pairs) != 0 {
			t.Fatal("hop reserved an active flow")
		}
		if got := h.packDatagram(source, hop, nil); (got == nil) != (h.guard != nil) {
			t.Fatal("hop decision changed for an existing flow")
		}
		for _, addr := range []string{"172.31.72.1:53", "172.31.72.3:53", "172.31.73.2:53", "198.18.1.2:443"} {
			target := M.ParseSocksaddr(addr)
			if _, err := h.PrepareConnection(N.NetworkUDP, source, target, nil, 0); err != nil {
				t.Fatalf("dropped %s: %v", addr, err)
			}
			if h.packDatagram(source, target, nil) == nil {
				t.Fatalf("skipped %s", addr)
			}
		}
	}
}

func TestHotspotLimitsOnlyNewFlowsOfOverloadedPair(t *testing.T) {
	var out bytes.Buffer
	h := testGateway(t, "1", false, &out)
	now := time.Unix(1, 0)
	src := M.ParseSocksaddr("192.0.2.1:2000")
	dst := M.ParseSocksaddr("203.0.113.2:53")
	for i := range 128 {
		src.Port = uint16(2000 + i)
		if !h.guard.admit(src, dst, now) {
			t.Fatalf("dropped flow %d", i)
		}
	}
	for i := range 128 {
		fresh := src
		fresh.Port = uint16(3000 + i)
		if h.guard.admit(fresh, dst, now) {
			t.Fatal("burst was admitted")
		}
		if h.packDatagram(src, dst, nil) == nil {
			t.Fatal("dropped an existing flow")
		}
	}
	if got := out.String(); got != "warn gateway udp growth limited pending=128 burst=64 window=1s dropped=1\n" {
		t.Fatalf("unexpected report %q", got)
	}
	if !h.guard.admit(M.ParseSocksaddr("192.0.2.2:3000"), dst, now) ||
		!h.guard.admit(src, M.ParseSocksaddr("203.0.113.3:53"), now) ||
		!h.guard.admit(src, M.ParseSocksaddr("203.0.113.2:443"), now) {
		t.Fatal("unrelated flow was blocked")
	}
	h.guard.release(src, dst)
	if !h.guard.admit(src, dst, now) {
		t.Fatal("released slot not available")
	}
	if !h.guard.admit(src, dst, now.Add(time.Second)) {
		t.Fatal("burst window did not recover")
	}
	for range 64 {
		h.guard.admit(src, dst, now.Add(30*time.Second))
	}
	if h.guard.admit(src, dst, now.Add(30*time.Second)) || strings.Count(out.String(), "warn ") != 2 {
		t.Fatal("repeated burst was not reported after cooldown")
	}
}

func TestHotspotSlowGrowthAndRelease(t *testing.T) {
	h := testGateway(t, "1", false, io.Discard)
	now := time.Unix(1, 0)
	src := M.ParseSocksaddr("192.0.2.1:2000")
	dst := M.ParseSocksaddr("203.0.113.2:53")
	for i := range 300 {
		src.Port = uint16(2000 + i)
		if !h.guard.admit(src, dst, now) {
			t.Fatalf("steady growth blocked at %d", i)
		}
		now = now.Add(20 * time.Millisecond)
	}
	for range 300 {
		h.guard.release(src, dst)
	}
	if len(h.guard.pairs) != 0 {
		t.Fatal("idle counters not released")
	}
}

func TestHotspotGateBeforeRelay(t *testing.T) {
	h := testGateway(t, "1", false, io.Discard)
	src := M.ParseSocksaddr("192.0.2.1:2000")
	dst := M.ParseSocksaddr("203.0.113.2:53")
	for i := range 128 {
		src.Port = uint16(2000 + i)
		if _, err := h.PrepareConnection(N.NetworkUDP, src, dst, nil, 0); err != nil {
			t.Fatalf("unexpected reject: %v", err)
		}
	}
	src.Port++
	if _, err := h.PrepareConnection(N.NetworkUDP, src, dst, nil, 0); err != tun.ErrDrop {
		t.Fatal("UDP pressure not checked before relay")
	}
	if _, err := h.PrepareConnection(N.NetworkTCP, src, dst, nil, 0); err != nil {
		t.Fatalf("TCP affected by UDP pressure: %v", err)
	}
}

func TestHotspotReusedSourceAfterEviction(t *testing.T) {
	h := testGateway(t, "1", false, io.Discard)
	now := time.Unix(1, 0)
	src := M.ParseSocksaddr("192.0.2.1:2000")
	dst := M.ParseSocksaddr("203.0.113.2:53")
	other := M.ParseSocksaddr("203.0.113.3:53")
	if !h.guard.admit(src, dst, now) || !h.guard.admit(src, dst, now) || !h.guard.admit(src, other, now) {
		t.Fatal("could not admit replacement flows")
	}
	h.guard.release(src, dst)
	for _, peer := range []M.Socksaddr{dst, other} {
		growth := h.guard.pairs[udpPair{src.Addr, peer.AddrPort()}]
		if growth == nil || growth.pending != 1 {
			t.Fatal("closing the evicted flow released a replacement")
		}
		h.guard.release(src, peer)
	}
	if len(h.guard.pairs) != 0 || !h.guard.admit(src, dst, now) {
		t.Fatal("source cannot be reused after release")
	}
}

func TestHotspotManyAnsweredFlowsStayOpen(t *testing.T) {
	h := testGateway(t, "1", false, io.Discard)
	now := time.Unix(1, 0)
	src := M.ParseSocksaddr("192.0.2.1:2000")
	for _, peer := range []string{"203.0.113.1:53", "203.0.113.2:443"} {
		dst := M.ParseSocksaddr(peer)
		first := pendingUDP{h.guard, src, dst}
		if !h.guard.admit(src, dst, now) {
			t.Fatal("failed to start first flow")
		}
		for i := range 2048 {
			src.Port = uint16(3000 + i)
			if !h.guard.admit(src, dst, now) {
				t.Fatalf("successful burst blocked at %d", i)
			}
			p := pendingUDP{h.guard, src, dst}
			p.answered(dst)
			p.answered(dst)
			if h.packDatagram(src, dst, []byte{1}) == nil {
				t.Fatal("no more traffic after first reply")
			}
			p.release()
		}
		key := udpPair{src.Addr, dst.AddrPort()}
		if g := h.guard.pairs[key]; g == nil || g.pending != 1 {
			t.Fatal("reply or close released an unrelated slot")
		}
		first.release()
		if len(h.guard.pairs) != 0 {
			t.Fatal("unanswered slot was not released")
		}
	}
}

func TestHotspotReleaseMatchesFirstDestinationAndSurvivesPortReuse(t *testing.T) {
	h := testGateway(t, "1", false, io.Discard)
	now := time.Unix(1, 0)
	src := M.ParseSocksaddr("192.0.2.1:2000")
	dst := M.ParseSocksaddr("203.0.113.1:53")
	key := udpPair{src.Addr, dst.AddrPort()}
	if !h.guard.admit(src, dst, now) {
		t.Fatal("failed to admit flow")
	}
	old := pendingUDP{h.guard, src, dst}
	old.answered(M.ParseSocksaddr("203.0.113.1:443"))
	if g := h.guard.pairs[key]; g == nil || g.pending != 1 {
		t.Fatal("wrong peer released slot")
	}
	old.answered(dst)
	if len(h.guard.pairs) != 0 || !h.guard.admit(src, dst, now) {
		t.Fatal("slot not freed on first reply")
	}
	old.release()
	if g := h.guard.pairs[key]; g == nil || g.pending != 1 {
		t.Fatal("late close released replacement flow")
	}
}

func TestHotspotLimitsSlowerUnansweredGrowthAndRecovers(t *testing.T) {
	var out bytes.Buffer
	h := testGateway(t, "1", false, &out)
	now := time.Unix(1, 0)
	src := M.ParseSocksaddr("192.0.2.1:2000")
	dst := M.ParseSocksaddr("203.0.113.2:53")
	for i := range 512 {
		src.Port = uint16(2000 + i)
		if !h.guard.admit(src, dst, now) {
			t.Fatalf("slower traffic blocked at %d", i)
		}
		now = now.Add(100 * time.Millisecond)
	}
	src.Port++
	if h.guard.admit(src, dst, now) {
		t.Fatal("slow growth without replies admitted")
	}
	if out.String() != "warn gateway udp growth limited pending=512 burst=64 window=10s dropped=1\n" {
		t.Fatalf("unexpected report: %q", out.String())
	}
	if !h.guard.admit(src, dst, now.Add(10*time.Second)) {
		t.Fatal("slow growth did not recover")
	}
}

func TestHotspotSuppressesOnlyGuardedTCPDenials(t *testing.T) {
	src := M.ParseSocksaddr("192.0.2.1:1234")
	dst := M.ParseSocksaddr("198.18.1.1:443")
	for _, test := range []struct {
		flag   string
		named  bool
		code   byte
		logged bool
	}{
		{"1", false, 2, false},
		{"1", false, 5, true},
		{"", false, 2, true},
		{"1", true, 2, true},
	} {
		var out bytes.Buffer
		h := testGateway(t, test.flag, test.named, &out)
		proxy := new(recordedGreeting)
		proxy.reply.Reset([]byte{5, 0, 5, test.code, 0})
		_, err := greet(proxy, commandConnect, dst)
		if err == nil {
			t.Fatalf("expected refusal code %d", test.code)
		}
		h.warnTCP(src, dst, err)
		if (out.Len() > 0) != test.logged {
			t.Fatalf("unexpected log for %v: %q", test, out.String())
		}
	}
}

func TestHotspotReportsCumulativeGuardDrops(t *testing.T) {
	var out bytes.Buffer
	h := testGateway(t, "1", false, &out)
	src := M.ParseSocksaddr("192.0.2.1:1234")
	hop := M.ParseSocksaddr("172.31.72.2:53")
	dst := M.ParseSocksaddr("203.0.113.1:53")
	now := time.Unix(1, 0)
	for range udpPendingThreshold {
		if !h.guard.admit(src, dst, now) || h.packDatagram(src, dst, nil) == nil {
			t.Fatal("ordinary UDP traffic rejected")
		}
	}
	if len(h.guard.changed) != 0 {
		t.Fatal("ordinary traffic triggered a drop report")
	}

	wait := make(chan time.Time, 1)
	emitted := make(chan time.Duration, 2)
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() {
		defer close(done)
		h.guard.reportCounters(ctx, func(delay time.Duration) <-chan time.Time {
			emitted <- delay
			return wait
		})
	}()
	defer func() {
		cancel()
		<-done
	}()
	checkReport := func(want string) {
		t.Helper()
		select {
		case delay := <-emitted:
			if delay != 5*time.Second {
				t.Fatalf("unexpected report interval %v", delay)
			}
		case <-time.After(3 * time.Second):
			t.Fatal("no counter report")
		}
		if got := out.String(); got != want {
			t.Fatalf("unexpected guard report %q", got)
		}
		out.Reset()
	}
	if _, err := h.PrepareConnection(N.NetworkTCP, src, hop, nil, 0); err != tun.ErrDrop {
		t.Fatal("TCP hop request accepted")
	}
	checkReport("info gateway counters hop=0 limit=0\ninfo gateway counters hop=1 limit=0\n")
	for range 500 {
		if _, err := h.PrepareConnection(N.NetworkUDP, src, hop, nil, 0); err != tun.ErrDrop {
			t.Fatal("UDP hop request accepted")
		}
		if h.packDatagram(src, hop, nil) != nil || h.guard.admit(src, dst, now) {
			t.Fatal("guard drop was skipped")
		}
	}
	if got := out.String(); got != "warn gateway udp growth limited pending=128 burst=64 window=1s dropped=1\n" {
		t.Fatalf("unexpected output during cooldown %q", got)
	}
	out.Reset()
	wait <- now
	checkReport("info gateway counters hop=1001 limit=500\n")
	if len(h.guard.changed) != 0 {
		t.Fatal("duplicate counter report queued")
	}
}
