module github.com/bor-project/amneziageo/libamneziawg-go

go 1.27.5

require (
	github.com/amnezia-vpn/amneziawg-go/v3 v3.1.20260828
	github.com/quic-go/quic-go v0.67.0
	gvisor.dev/gvisor v0.0.0-20260122175437-89a5d21be8f0
)

require (
	github.com/google/btree v1.1.3 // indirect
	github.com/quic-go/qpack v0.6.0 // indirect
	golang.org/x/crypto v0.62.0 // indirect
	golang.org/x/exp v0.0.0-20261221221335-b60be12c2001 // indirect
	golang.org/x/net v0.65.0 // indirect
	golang.org/x/sys v0.51.0 // indirect
	golang.org/x/text v0.45.0 // indirect
	golang.org/x/time v0.16.0 // indirect
	golang.zx2c4.com/wintun v0.0.0-20230126152724-0fa3db229ce2 // indirect
)

replace github.com/amnezia-vpn/amneziawg-go/v3 => ../amneziawg-go
