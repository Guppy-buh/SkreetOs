# Phone, hub and Windows PC: setup and troubleshooting

The phone never talks to a Windows PC directly. It opens the hub's page (SkreetOs on the always-on Linux machine), and each
Windows PC connects out to that hub. Everything goes over Tailscale.

```
phone ──(Tailscale, port 8377 Personal / 8378 Work)──► hub ◄──(Tailscale, port 8387 Personal / 8388 Work)── Windows PC
```

The full install steps are in [LINUX.md](LINUX.md#always-on-steam-machine-hub-skr-023). The design, including every refusal
code, is in [SYNC.md](SYNC.md). This page is the short version.

## Setup

1. **Tailscale** on the hub machine, the phone and each PC, all signed in to the same tailnet. In the tailnet policy, let the
   phone reach the hub's phone ports (8377, 8378) and the PCs reach its sync ports (8387, 8388). Never forward these ports on
   your router.
2. **Keep the hub awake.** A hub that's asleep can't serve the phone or the PCs. Turn off sleep in its power settings, in Gaming
   Mode too.
3. **Pair the phone with the hub.** On the hub, as that profile's Linux user, run `skreetos --hub personal --pair` (or `work`;
   [LINUX.md](LINUX.md) has the full command with `sudo -u`).
   Open the address it prints on the phone, enter the one-time code there and nowhere else, and bookmark the page.
4. **Pair the PC with the hub.** On the hub, as the same user, run `skreetos --hub personal --pair-pc`. On the PC, open **Settings → Connections
   → SkreetOs hub**, paste the link and click **Pair with hub**. Check the profile and address, then click **Pair this PC**.
   The link works once, for 10 minutes. It's a temporary secret: paste it only into that box, never into a chat.
5. **Allow what you want.** On the PC's hub card: **Also copy chat messages** lets the phone read its chats, and **Allow control
   from my phone** lets the phone message, start and stop agents and answer approvals on that PC. Both are off until you turn them on.

Tokens are stored for you: on the PC in Windows Credential Manager, on the phone in the browser's storage for that hub's page.
You never need to copy or type a token, and SkreetOs never shows one or writes one to a log.

## What the status means

**On the PC** (the badge on the **SkreetOs hub** card):

| Badge | Meaning |
|---|---|
| Up to date | Connected, and the hub has everything |
| Syncing | Connected, copying |
| Connecting | Trying to reach the hub right now |
| Offline | The hub couldn't be reached. The card says why and when SkreetOs tries again by itself. **Try now** tries at once |
| Stopped | The hub refused this PC, or the PC refused the hub. This isn't retried by itself: read the message, fix it, then **Try again** |

Waits between tries grow from 1 second up to 1 minute. They start short again when Windows wakes from sleep, when the network
changes, or when you click **Try now**. Your work on the PC goes on while it's offline, and changes are copied once it's back.

**On the phone** (the bar under the header):

| Bar | Meaning |
|---|---|
| No bar | Connected. Changes show up live |
| "Reconnecting to SkreetOs…" with a spinner | Trying right now |
| "Can't reach SkreetOs… Trying again in N s." with **Try now** | The hub didn't answer. See below |
| "SkreetOs answered with an error…" | The hub is up but had a problem. It retries by itself; if it keeps happening, check the hub's log |
| "This phone is offline." | The phone has no network. It reconnects by itself when the network is back |
| "Connected to SkreetOs again." (green, briefly) | It's back |

Each PC on the phone's page shows **Online**, or **Last seen** with a time. What you send to a PC that's offline waits on the hub
until it's back (up to a day for an agent, else a week), except approvals and stopping an agent, which only work while it's online.

## Troubleshooting

| What you see | What to check |
|---|---|
| PC: "This PC can't find *hub*." | Tailscale is off or signed out on the PC, or the hub's name changed. Run `tailscale status` on the PC |
| PC: "*hub* didn't answer. It may be asleep…" / Phone: "Can't reach SkreetOs. The hub may be asleep…" | Wake the hub. Check Tailscale is on at both ends (`tailscale ping <hub>`). On the phone, try with Wi-Fi off to rule out the local network |
| PC: "*hub* answered, but SkreetOs isn't running there." | On the hub: `systemctl is-active skreetos@personal.socket skreetos@personal.service` (or `work`). Expect `active` twice |
| PC: "The connection to *hub* dropped." | Usually a sleep or network change at either end. It reconnects by itself |
| PC: "This PC has no network connection right now." | The PC's own network is down |
| PC: Stopped, "This isn't the hub this PC is paired with." or "This is a different … hub" | Another program answered at that address, or the hub was set up again. If you reinstalled the hub, use **Replace hub** with a new link |
| PC: Stopped, "This PC isn't paired with the hub any more." | It was removed on the hub (`--remove-pc`). Click **Unpair**, then pair again |
| PC: Stopped, a sentence about Personal and Work | The PC and the hub are different profiles. A Personal PC only pairs with the Personal hub |
| PC: Stopped, "Update SkreetOs on this PC / on the hub" | Versions are too far apart. Update the side it names |
| Phone: the pairing screen comes back | The phone's sign-in was removed on the hub. Run `--pair` again |
| Phone: a PC shows "Last seen …" while it's on | The PC is offline from the hub's view: look at its own hub card for the reason |
| Phone: approvals of a PC disappeared | That PC went offline. They're still open on the PC's own screen |

The hub notices a PC that went away (asleep, cable out) within about 45 seconds. A PC notices a dead hub just as fast, and the
phone within 35 seconds.

When you ask for help, send the badge and the sentence the card or bar shows. They name the hub's host and the kind of failure,
and never a token, a code or a link. Don't send screenshots of the pairing link or the `--pair` output.

## What was tested

The PC's reconnect loop and its messages are checked against a real hub process on one machine (`tests/SyncPairingTests.cs`:
*ComesAndGoes*, *Hurried*; `tests/SyncTests.cs`: *Reach*). The phone's bar is checked in Node (`tests/web/connection.test.mjs`).
A real phone, a real sleeping hub, and Windows waking from sleep haven't been tried with these changes yet.
