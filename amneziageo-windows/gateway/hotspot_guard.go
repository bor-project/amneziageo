package main

import (
	"context"
	"fmt"
	"net/netip"
	"os"
	"sync"
	"time"

	M "github.com/sagernet/sing/common/metadata"
)

const (
	udpPendingThreshold = 128
	udpSlowThreshold    = 512
	udpSlowWindow       = 10 * time.Second
	udpBurstThreshold   = 64
	udpBurstWindow      = time.Second
	udpReportInterval   = 30 * time.Second
)

type hotspotGuard struct {
	hop      netip.Addr
	log      *lines
	mu       sync.Mutex
	pairs    map[udpPair]*udpGrowth
	dropped  uint64
	reported time.Time
	counters guardCounters
	changed  chan struct{}
}

type guardCounters struct {
	hop, limit uint64
}

type udpPair struct {
	client      netip.Addr
	destination netip.AddrPort
}

type udpGrowth struct {
	pending int
	recent  [udpBurstThreshold]time.Time
	next    int
}

type pendingUDP struct {
	guard               *hotspotGuard
	source, destination M.Socksaddr
}

func (p *pendingUDP) answered(from M.Socksaddr) {
	if p.guard != nil && p.destination == from {
		p.release()
	}
}

func (p *pendingUDP) release() {
	if p.guard != nil {
		p.guard.release(p.source, p.destination)
		p.guard = nil
	}
}

func newHotspotGuard(named bool, adapter netip.Prefix, log *lines) *hotspotGuard {
	if named || os.Getenv("AMNEZIAGEO_HOTSPOT_GUARD") != "1" || !adapter.Addr().Is4() {
		return nil
	}
	guard := &hotspotGuard{
		log:     log,
		pairs:   make(map[udpPair]*udpGrowth),
		changed: make(chan struct{}, 1),
	}
	if adapter.Bits() == 24 && adapter.Addr() == adapter.Masked().Addr().Next() {
		guard.hop = adapter.Addr().Next()
	}
	return guard
}

func (g *hotspotGuard) dropHop(destination M.Socksaddr) bool {
	if !g.hop.IsValid() || destination.Addr != g.hop {
		return false
	}
	g.mu.Lock()
	g.counters.hop++
	g.notify()
	g.mu.Unlock()
	return true
}

func (g *hotspotGuard) notify() {
	select {
	case g.changed <- struct{}{}:
	default:
	}
}

func (g *hotspotGuard) reportCounters(ctx context.Context, after func(time.Duration) <-chan time.Time) {
	var previous guardCounters
	g.log.Info("gateway counters hop=0 limit=0")
	for {
		select {
		case <-ctx.Done():
			return
		case <-g.changed:
		}
		g.mu.Lock()
		current := g.counters
		g.mu.Unlock()
		if current == previous {
			continue
		}
		previous = current
		g.log.Info(fmt.Sprintf("gateway counters hop=%d limit=%d", current.hop, current.limit))
		select {
		case <-ctx.Done():
			return
		case <-after(5 * time.Second):
		}
	}
}

// Counts unanswered UDP flows for one client and its first destination.
func (g *hotspotGuard) admit(source, destination M.Socksaddr, now time.Time) bool {
	key := udpPair{source.Addr, destination.AddrPort()}
	g.mu.Lock()
	growth := g.pairs[key]
	if growth == nil {
		growth = &udpGrowth{}
		g.pairs[key] = growth
	}
	oldest := growth.recent[growth.next]
	growth.recent[growth.next] = now
	growth.next = (growth.next + 1) % udpBurstThreshold
	elapsed := now.Sub(oldest)
	fast := growth.pending >= udpPendingThreshold && elapsed < udpBurstWindow
	slow := growth.pending >= udpSlowThreshold && elapsed < udpSlowWindow
	if !fast && !slow {
		growth.pending++
		g.mu.Unlock()
		return true
	}
	g.counters.limit++
	g.notify()
	g.dropped++
	if !g.reported.IsZero() && now.Sub(g.reported) < udpReportInterval {
		g.mu.Unlock()
		return false
	}
	pending, dropped := growth.pending, g.dropped
	g.dropped = 0
	g.reported = now
	g.mu.Unlock()
	window := udpBurstWindow
	if !fast {
		window = udpSlowWindow
	}
	g.log.Warn(fmt.Sprintf("gateway udp growth limited pending=%d burst=%d window=%s dropped=%d", pending, udpBurstThreshold, window, dropped))
	return false
}

func (g *hotspotGuard) release(source, destination M.Socksaddr) {
	key := udpPair{source.Addr, destination.AddrPort()}
	g.mu.Lock()
	defer g.mu.Unlock()
	growth := g.pairs[key]
	if growth != nil {
		growth.pending--
		if growth.pending == 0 {
			delete(g.pairs, key)
		}
	}
}
