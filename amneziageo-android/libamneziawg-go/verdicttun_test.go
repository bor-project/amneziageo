//go:build android

/* SPDX-License-Identifier: MIT */

package main

import (
	"testing"
	"time"
)

func TestLiveDirectReturnsAfterExclusionExpires(t *testing.T) {
	tests := []struct {
		name        string
		ttl         time.Duration
		idle        time.Duration
		touchOffset time.Duration
	}{
		{"configured TTL", 10 * time.Second, 10 * time.Second, 0},
		{"exclusion TTL limit", 2 * time.Hour, time.Hour, 0},
		{"packet timestamp precedes snapshot", 10 * time.Second, 10 * time.Second, -time.Nanosecond},
	}
	for _, test := range tests {
		t.Run(test.name, func(t *testing.T) {
			const address = uint32(0xc0000201)
			live := newLiveSet(test.ttl, 4096)
			start := time.Unix(60, 0)
			live.note(address, verdictDirect, start.UnixNano())
			select {
			case <-live.changes:
			default:
				t.Fatal("adding a direct address did not wake the host")
			}
			revision := live.direct.Load()

			due := start.Add(test.idle)
			if next := live.sweep(due.UnixNano()); next != 0 || live.size() != 1 {
				t.Fatal("the direct address should remain available in the hot set")
			}
			live.snapshot(due.UnixNano())

			touch := due.Add(test.touchOffset)
			live.note(address, verdictDirect, touch.UnixNano())
			select {
			case <-live.changes:
			default:
				t.Fatal("renewing an expired direct address did not wake the host")
			}
			if got := live.snapshot(due.UnixNano()); got != "192.0.2.1 direct 0\n" {
				t.Fatalf("unexpected live addresses: %q", got)
			}
			live.note(address, verdictDirect, touch.Add(time.Second).UnixNano())
			if got := live.direct.Load(); got != revision+1 {
				t.Fatalf("revision after renewal = %d, want %d", got, revision+1)
			}
			select {
			case <-live.changes:
				t.Fatal("refreshing an active direct address woke the host")
			default:
			}
		})
	}
}
