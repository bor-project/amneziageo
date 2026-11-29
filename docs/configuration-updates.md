# Configuration updates

Windows and Linux agents run scheduled checks at startup and while the agent is running, including with the window closed. Android checks when the activity enters the foreground and periodically while it remains there. The subscription auto-refresh setting and provider or local interval apply on all three platforms. The VPN can be disconnected. Apple clients have a separate lifecycle.

Scheduled auto-refresh checks the installed members of each subscription. If fresh hello responses carry matching per-configuration revisions for every installed member, it records a successful check without fetching the subscription. Otherwise it fetches using the stored certificate settings, compares the revision against any fresh hello revision available for that member, validates changed files, and preserves local changes made during the check. A legacy provider without the per-configuration field uses the subscription download and normal comparison path.

A successful rewrite of an installed file retains its name and separately stored routing, DNS and proxy preferences. The runtime reapplies the affected active profile. An inactive profile is updated without starting a VPN. Identical revisions do not restart the tunnel. A failed read or validation leaves the existing configuration available for a later check. A scheduled check considers installed members; use an explicit subscription refresh for new members.

Authenticated hello can separately discover a pending update for manual review. The prompt and single-profile apply operation are described in [Configuration update confirmations](configuration-update-confirmations.md). The bulk refresh command remains available when scheduled refresh is off.
