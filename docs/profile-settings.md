# Settings for a VPN profile

On Windows, Linux and Android the agent resolves each configuration independently.
Open its settings to see the protocol, endpoint, settings revision and any required
or recommended values. The connection button, service and command line use the
same result. The routing switch controls the existing routing list for that
profile. [Server routes](configuration-updates.md#server-routes) have their own
revision.

## Precedence

1. A required section applies even when the device has a different saved value.
   The client displays the value read-only and refuses changes to that field.
2. An explicit local choice overrides a recommendation. Saving another field
   leaves the original preference intact. A choice retained from an older
   profile is recognized by its saved choice flags or its non-default value.
3. Otherwise, a recommendation supplies the initial value.
4. Without a section the existing defaults apply. Xray retains TUN and the
   device keeps control of coexistence with other VPNs.

When the publisher releases a requirement the saved preference becomes active
again. A new recommendation fills an unconfigured field. Changes that require
a tunnel restart take effect on reconnect. A change to one profile does not
replace preferences for other active tunnels.

## Version 1

| Section | Supported values | Scope |
| --- | --- | --- |
| `mtu` | `auto` or 1280 through 1500 | AmneziaWG and Xray |
| `ipv6` | `auto`, `on`, `off` | AmneziaWG and Xray |
| `routing` | `1`, `0` | AmneziaWG and Xray. A server restricted to its own lists keeps routing enabled. |
| `hold` | `1`, `0` | Only `1` may be required. |
| `inbound` | `0` | AmneziaWG on supported platforms. The server can close inbound access. |

The server owns the peer and endpoint data in the original configuration.
Local editing of the source file is separate from changing a client setting.
A plain third-party Xray link contains no client policy. Server-side access
limits and revocation continue to depend on server enforcement.

## Refresh and validation

The agent advertises `X-AG-Settings: v1` for AmneziaWG hello, signed Xray hello
and native HTTPS mixed manifests. An ordinary native Xray subscription can
return a Base64 or plain list of links. The agent checks its companion mixed
manifest against the actual links, profile IDs and revisions. The agent uses
the original issuer of a signed personal subscription even if a linked node
serves the connection.

A snapshot identifies an issuer, a profile, a protocol and a positive revision.
Each section has an ID, version, required flag, value and lower-case SHA-256 hash.
The input to the hash is UTF-8 `id\n1\nrequired\nvalue` with three LF separators,
a flag of `1` or `0`, and no trailing newline. Authentication comes from the
delivery channel. The hash checks the content.

The agent validates the entire snapshot before applying it. A higher revision
with unchanged sections does not restart a tunnel. Invalid, stale or incomplete
updates leave the last confirmed settings in place. Check the update status in
the profile or subscription and refresh after connectivity returns. A higher
revision with an empty section list explicitly releases all settings.

For a reproducible check, publish a recommended MTU, override it locally, then
make a different MTU mandatory. Refresh and verify that the field is locked.
Remove the requirement, refresh again and check that the local MTU returns.
Repeat while another profile uses a different value.
