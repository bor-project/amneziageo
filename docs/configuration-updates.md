# Configuration updates

Windows and Linux agents run scheduled checks at startup and while the agent is running, including with the window closed. Android checks when the activity enters the foreground and periodically while it remains there. The subscription auto-refresh setting and provider or local interval apply on all three platforms. The VPN can be disconnected. Apple clients have a separate lifecycle.

## Profile settings

See [Settings for a VPN profile](profile-settings.md) for recommendations, required values and update handling.

## Device binding and client restrictions

The server administrator can turn on device binding, restrict a configuration to AmneziaGeo,
or use both controls. Both are off by default. Importing a profile, refreshing a subscription
and checking routes do not claim a device binding. The first authorized connection attempt
claims it, even if the network later prevents the tunnel from starting. A personal subscription
can still have its own enrollment and approval process.

Windows, Linux and Android use a random identifier stored in the installation's private state.
This identifier can change when you reinstall the app or clear its data. Android and Android TV
need no additional permission for it. If the server reports a different device, ask the
administrator to unlink the old installation, then connect from the intended device first.
Unlinking leaves device binding enabled. Anyone with the configuration could attempt to
claim it while it is unbound.

The agent requests access from the profile's hello service before starting a protected
tunnel. For AmneziaWG, the agent sends the installation identifier inside the encrypted
request only after the server has confirmed the device requirement. Signed Xray links
use their verified HTTPS endpoint. Xray tickets delivered in a subscription must match
the profile and publisher host. A personal subscription also verifies the issuer and
signing key against its manifest. Keep the complete link when importing a signed profile.

The access check supplies the running tunnel's AmneziaWG preshared key or Xray credential.
The saved profile, update history and Android restart request keep the original configuration.
Android checks again when restoring a session. A refusal stops the attempt and shows a
message. If the agent cannot confirm access for a known restricted profile, check that the
server's hello endpoint is reachable and try again. An ordinary configuration without a
restriction continues to use its original keys.

The installation identifier and client metadata describe the requesting app. They do
not attest the physical device or prove that a modified client is genuine.

## Server routes

Open a configuration and choose **Show** in the **Routing** row. The switch chooses the routing
policy for this configuration. The adjacent action opens a read-only page with the source,
server update time, addresses, DNS and any server FakeDNS range. Back returns to the same draft.
Use **Try again** if the agent could not download the first required set.

An AmneziaGeo subscription can include the routes or supply a version that the agent retrieves
with the same device authorization. An individual AWG profile can carry a `# ag-routes: hello`
line. An individual signed Xray link uses its verified hello endpoint. The agent checks for
changes during normal refresh, saves a verified set separately for each profile and waits for
a required first load before connecting. A new route revision can arrive without a new VPN file.
A profile without this service, including an ordinary third-party link, keeps its original behavior.

With local routing off, the tunnel uses the verified server routes. Switching local routing on
restores the selected lists. Mandatory list restrictions still apply. The agent keeps the
server set for the next switch. Server FakeDNS requires a supported resolver and range on the
same VPN. The Xray client and server FakeDNS modes are mutually exclusive.

## Subscription routing and list ownership

For a matching installed profile, the agent can send `subscriptionSync` in hello using
`mixed-v1` with `routing: "v1"` or `personal-v2`. A `current` reply allows reuse of
the applied revision. A `changed` or `check` reply triggers an index check. The agent
keeps managed routes, list assignments and restrictions when a short reply leaves out
their bodies. Full hello remains available for standalone profiles and older servers.

The mixed HTTPS index uses `?format=mixed&routing=v1`. Its shared `routingCatalog`
contains preset definitions and geo sources. Each member names its own preset IDs and
required-list policy. Inline routes arrive in the index. Separate routes and the catalog
use revision-specific URLs. Check the original bytes against the expected digest before
saving. An unchanged tunnel file can reuse its installed copy after a DNS or CIDR edit.
The personal signed index carries a device-scoped catalog stamp. Retry missing parts
before acknowledging the new version, even if a repeated check returns HTTP 304.

A preset is identified by its publisher and ID. Renaming a preset or removing one of
several owners preserves the list. A default fills an empty selection. Editable updates
wait for acceptance, read-only updates replace the managed rules, and a required-list
policy limits the profile to its assigned lists. Explicit withdrawal clears the assignment.
When no profile still requires that policy, a local selection can be used again.

An external Happ feed with supported Xray links can offer lists for manual selection.
Happ routing metadata cannot lock local routing or install a global geo database.
Check the relevant geo tags on the device before relying on imported rules.

## Personal subscriptions

One AmneziaGeo invitation can supply both AmneziaWG and Xray profiles. Import the full invitation,
including its fragment. Keep it private. The agent stores the invitation separately from the address
shown in the subscription list. Importing it again on the same installation refreshes the same
subscription. A device awaiting approval can receive its first profiles without another import.

The agent checks the signed manifest against the publisher, subscription, device and previously
accepted version. It uses only mirrors authorized in a verified manifest. A profile keeps its local
name and preferences when its server name or position in the list changes. A transport change that
needs confirmation remains staged until the user applies that revision.

If one file fails to download or validate, other profiles can still update. The agent retries unfinished
work even when the server reports an unchanged list. It records the version applied locally separately
from the version acknowledged by the publisher. A lost acknowledgement does not require the files
to be installed again.

In Configurations, profiles from the same personal subscription share a header. History shows
the last 32 changes, the latest version received, the version installed and the version acknowledged
by the publisher. The public address omits the query and the invitation fragment. Open the profile
itself to view its configuration. Editing a local name or connection setting preserves the draft
when the agent refreshes the list.

Use Retry on a failed profile to fetch it again. The agent checks the current manifest and honors
withdrawals before retrying. It leaves other downloads and pending revisions alone. Compatible
AmneziaWG changes update the saved configuration without restarting the current tunnel. Settings
read only at startup take effect on the next connection. For changes that require coordination,
use Reconnect on the active profile to switch to the offered revision.

A missing or pending file alone does not remove a working profile. A signed withdrawal retires the
specified generation. A blocked or revoked device loses access to all profiles from that subscription.
If the active profile is withdrawn, the agent looks for an eligible backup. With traffic protection
enabled, the agent can keep traffic on hold until a replacement is ready. A manual disconnect
cancels the pending switch.

## Other subscriptions

For a provider without subscription-level change signals, scheduled auto-refresh checks the installed members of each subscription. If fresh hello responses carry matching per-configuration revisions for every installed member, it records a successful check without fetching the subscription. Otherwise it fetches using the stored certificate settings, compares the revision against any fresh hello revision available for that member, validates changed files, and preserves local changes made during the check. A legacy provider without the per-configuration field uses the subscription download and normal comparison path.

A successful rewrite of an installed file retains its name and separately stored routing, DNS and proxy preferences. The runtime reapplies the affected active profile. An inactive profile is updated without starting a VPN. Identical revisions do not restart the tunnel. A failed read or validation leaves the existing configuration available for a later check. Scheduled checks cover installed profiles. Use a manual refresh to reconcile the entire list, including removals.

Authenticated hello can separately discover a pending update for manual review. The prompt and single-profile apply operation are described in [Configuration update confirmations](configuration-update-confirmations.md). The bulk refresh command remains available when scheduled refresh is off.

## Subscription change notifications

With automatic updates enabled, the client watches the saved HTTPS subscription URL and the
authorized public replicas learned from hello. This runs alongside scheduled checks. Windows
and Linux listen while the agent runs. Android and Android TV listen while the app is open.
Each request compares the last known version with the server copy, so a client can catch up
after an interruption. If a server does not support notifications, manual and scheduled
checks still work.

When the saved URL announces a new version, the client downloads the full subscription and
checks the content against the announced version. A full subscription can add missing profiles.
Profiles absent from this response remain on the device. A public replica can update an existing
profile only while the device holds its keys and a valid permission.

The client groups notifications for one subscription and verifies the local files and permissions
before writing. Duplicate notifications leave the files alone. A local edit during download cancels
that update. If the device has lost its keys and the full URL is offline, import a new full
subscription from the provider.

## Linked servers in hello

The client keeps the verified `linkedNodes` catalog with the configuration across restarts.
It checks the issuer, signing key, client and VPN public keys, revision and expiry. Entries
are unique by server, role and resource ID. A newer valid list replaces the cached list,
including when it is empty. A timeout, an older revision or a legacy response without the
catalog leaves unexpired entries available. Clearing the server cache invalidates pending writes
and removes the saved catalog. User preferences and proxy priorities remain unchanged.

## Backup subscription sources

When the original subscription source is unreachable, the client tries the sources authorized for that subscription in a previously verified hello. The permissions are stored across restarts. A network interruption during TLS can trigger fallback. A certificate validation failure at the original source stops the update.

The client checks the authorization, profile identity, signature and revision before applying the newest acceptable response it receives. It can update public settings of existing profiles while retaining their private keys, local preferences, order and subscription membership. A first import uses the supplied full subscription URL from the original server or an authorized full replica. Automatic fallback only refreshes existing profiles and cannot recover lost keys. Unavailable or incomplete backup responses leave the saved profiles intact.

A public update can replace `Address`, `DNS`, `MTU`, `Endpoint`, `AllowedIPs` and
`PersistentKeepalive`. The signed profile must match the issuer, subscription, member
and local key material, including the preshared key when present. A matching name or list
position cannot authorize the change. The client checks the binding again before writing
and leaves the previous configuration intact if the local keys changed during the request.

A change of mirror alone keeps the current VPN server. When both servers use replica protocol
version 4, a signed update can move the same profile to another VPN interface and replace the
server public key. The client verifies the new key against the existing client key, preshared key
and AmneziaWG parameters. If these checks fail, the saved profile stays in place. Version 3
requires the original interface and server key.

## Backup VPN servers

The original server can advertise additional VPN endpoints for this profile in an authenticated hello.
Each backup must already have a peer for the device's public key and permission to publish that peer.
Refresh the profile's server information while the original is reachable. A subscription mirror alone
does not provide VPN access.

In single-connection mode, open the configuration to set the primary and backup order. Without a
preference the original comes first. The client remembers the order by server and interface even if the
catalog changes order. Changing a priority applies on the next dial. An active connection stays up.

When a proxy is enabled, the client uses the configured proxies in order for the original VPN server.
It does not connect directly to a backup server if the proxy fails. Turning the proxy off restores the
saved VPN server order.

After a confirmed outage the client tries other eligible servers before retrying the failed one. Each
backup must still authorize the device when contacted. Its connection settings are used in memory.
The saved profile and private key stay on the device. Disconnect to stop the attempts. With traffic
protection on, recovery may temporarily restrict other outbound connections until the replacement
tunnel is ready. Multiple simultaneous connections keep their existing roles and routes.
