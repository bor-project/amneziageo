# Transport proxy catalog v2

The shared catalog combines local entries with authenticated server publications.
Each configuration stores its own ordered list of `source/id` references, disabled
entries and a separate switch for using the list. An automatic publication can
preselect entries for a new configuration. Proxy use starts off. Turning it off
keeps the selection and connects directly over UDP. Deselecting the last entry
turns the switch off. Selecting an entry again leaves the switch off.

## Connection order

With proxies on, the client tries selected entries in list order. It may retry
another IP address for the same proxy. A transport failure or a missing VPN
handshake can advance the attempt to the next selected entry. A fresh VPN
handshake ends the search. If the cycle fails, the client reports the error
without switching to direct UDP. Cancellation and configuration errors stop
the cycle.

Windows allows up to 20 seconds per attempt and 70 seconds per cycle. Linux,
Android and Android TV use 10 and 40 seconds respectively. The cycle deadline
can expire before every entry has been tried.

Refreshing a publication updates connection details. After a manual reorder,
the client keeps the chosen order and appends new entries. Disabled entries are
skipped. A change of priority alone keeps the active connection if its proxy
is still selected. A legacy single choice remains usable.

## Published contract

`features.proxiesV2` contains `version: 2`, a stable source GUID, `items`, and the
source proof. The `automatic` flag identifies an ordered offer for the configuration.
Each item retains its stable `id`, name, public host,
port, path, update time, authorization and destination restrictions.

| Transport | Descriptor | Authorization | Certificate |
| --- | --- | --- | --- |
| `websocket` | No `http`, `quic` or `xhttp` descriptor | `bearer` | Required `tls.enabled: true` |
| `http` | `http.version: 2`, `method: GET`, `dataPlacement: header` | `hmac-sha256-v2` | Required `tls.enabled: true` |
| `http` | `http.version: 2`, `method: POST`, `dataPlacement: body` | `hmac-sha256-v2` | Required `tls.enabled: true` |
| `quic` | `quic.version: 1`, `protocol: webtransport`, `datagrams: framed-stream` | `bearer` | Required |

Current connections require TLS. Identity uses `tls.serverName` and the optional
SHA-256 certificate pin. The port does not determine whether TLS is enabled.

Publish DNS `A` and `AAAA` records for the public proxy host to offer both IP
versions. The client can retry the same proxy at another address after a network
failure or a missing VPN handshake. It retains the TLS identity, destination and
authorization. A literal proxy IP selects a single address.

HTTP credentials are nonempty UUIDs. The signed HTTP v2 protocol derives its key
from the canonical UUID and transmits a key identifier and request MAC. When the
offer specifies the Authorization header, the client also sends the access token
as a Bearer credential. The actual HTTP method participates in the signature.
Challenge and response verification, epoch, nonce, payload hash, replay checks
and datagram framing remain part of the protocol.

GET sends uplink data in headers and has no request body. POST sends data in the
body. Neither mode substitutes the other method. A GET-only CDN route requires
header forwarding, HTTPS to the CDN and HTTPS to the origin. Private HTTP GET
against a server affected by AG-787 can fail during the challenge.

Destination restrictions are common to every transport. They apply to local
entries and publications, independently of availability. A denied or missing
destination does not cause a direct connection.

## Compatibility and migration

Clients prefer `proxiesV2`. If that feature is present but malformed or has an
unsupported version, the catalog reports an error and does not fall back to
`proxies`. A `proxiesV2` feature must contain catalog version 2; `proxies` must
contain version 1.

The client reads old `proxies` hello catalogs and stored WS entries. A usable
legacy definition must satisfy current TLS checks. Legacy per-interface WS settings remain
supported. A version-1 experimental `xhttp` item becomes canonical HTTP GET only
when its `xhttp.version` is explicitly 2 or a signed v2 probe confirms the same
entry. Its name alone is not proof of the protocol. Unconfirmed entries remain
visible and stored; a failed confirmation never changes the selected transport.

Migration retains source IDs, item IDs, credentials, selections, server
publications and destination restrictions. Probe confirmation compares the
complete entry before storing its result, so an in-flight probe cannot upgrade
an edited entry. Repeated old hello responses retain confirmation for unchanged
connection parameters. Name-only edits also retain that confirmation.

Export/import carries HTTP method, certificate choice, QUIC descriptor and
restrictions. Removed entries retain their last public metadata for selections
that still reference them. Saved selection and actual running transport are
reported separately; editing a saved method does not relabel an active session.

## Local CLI and editor

`transport-proxy save --config "Office VPN" --file path.json` creates a local
proxy using the same item shape. The configuration must already exist. Its exact
name becomes the local proxy's owner, so the UI can offer that proxy for the
configuration. Destination restrictions still apply; creating a proxy does not
select or enable it.

`transport-proxy save local-id --file path.json` updates an existing local proxy
and keeps its owner and `source/id`. An optional `--config "Office VPN"` must
match the existing owner. For an older entry without an owner, that option binds
the entry explicitly; an update without it keeps the entry unowned and unavailable
in the UI. Entries are never assigned to other configurations automatically.

`transport-proxy list` lists public metadata. `showlocal source/id` includes the
local credential and must be treated as private output.

`config proxy config-name source/id` selects a specific item from any source;
`config proxy config-name none` selects direct UDP. Server entries are read-only
in the editor. New local creation offers WebSocket, HTTP and QUIC. HTTP exposes
GET and POST as explicit choices. The editor accepts a TLS name and certificate
fingerprint for verification. Only
confirmed HTTP GET uses the application icon.

## Platform integration

Windows, Linux and Android/TV integrate WebSocket, signed HTTP GET/POST and
TLS QUIC. Runtime support and a successful proxy availability check are separate
from successful VPN forwarding to the configured destination. Apple clients
are outside this document.
