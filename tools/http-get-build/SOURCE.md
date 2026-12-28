# Transport runtime

The desktop carrier compiles `cmd/http-get-proxy` from the shared Go module with
Go1.27.3. It supports signed HTTP GET/POST v2 and QUIC WebTransport framed-stream
v1. The legacy GET profile remains readable. Canonical profiles explicitly carry
the method, certificate choice and destination; unsupported modes do not fall back.

QUIC uses [quic-go v0.67.0](https://github.com/quic-go/quic-go/releases/tag/v0.67.0)
and its HTTP/3 API with the server's WebTransport stream contract. No separate
WebTransport wrapper is linked. Dependencies and checksums are pinned in the
shared module's `go.mod` and `go.sum`. The `licenses` directory contains their
redistribution notices.

## Standalone build

Run this command from `tools/http-get-build` with Go 1.27.3 on `PATH`. Replace
`CACHE_DIR` with an absolute path outside the checkout.

```sh
go run -mod=readonly . -cache "CACHE_DIR" -os windows -arch amd64
```

The supported targets are `windows` and `linux` on `amd64` or `arm64`. The builder
writes the executable and `runtime.receipt` to `CACHE_DIR/v1/<os>/<arch>`.
The receipt binds the source files, notices, Go version, target and executable
hash. For `XHttpProcessTests`, place `http-get-proxy.exe` on Windows or
`http-get-proxy` on Linux alongside the test assembly.

Private profiles travel over redirected standard input, rather than process
arguments or temporary files. Version capabilities are checked before startup.
Canonical startup waits for the transport session; cancellation and parent
termination close the owned process. Legacy callers retain their existing marker.

HTTP GET carries uplink data in headers and no body. POST carries data in its body
and binds POST in its MAC. Both verify signed replies. QUIC verifies its TLS
certificate or explicit pin and preserves UDP boundaries with a two-byte length.
