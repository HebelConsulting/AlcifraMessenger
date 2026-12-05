# 0001 — A message travels live to open screens, push is for closed apps

**Status:** Accepted — owner decision 2026-12-05 (owner report: the phone in front never showed a reply by itself)

## Context

A sent message reached the other members in two ways, and only two: the core's **signal** — folded into their unread
notification and delivered as a **push** to their phones (core ADR 0919/0951, ntfy and APNs) — and their next read,
whenever that happened. The Messenger's screens reload an arrival through `MessengerScreens.Arrived` (#26): the open
list and the thread the push names read again, coalesced and paused-aware.

The gap was visible the moment two phones tested against each other (Pixel ↔ iPad, demo tenant): the "is typing"
indicator worked — it rides the core's live hub (ABI 1.25, core ADR 0957) — while a sent message produced **no tray
notification** and **no refresh**: the open screen sat still until the user pulled, because everything about a message
waited for a push. The push itself was also down on the test installation (a development APNs key against the
production environment, and no UnifiedPush registration on the Android side), but the design fault is independent of
that: **a push wakes a closed app; a screen in front already holds a live connection.**

## Decision

1. **The module announces a message change to the other members' open apps over the live hub**, as a `message` event
   naming the conversation, the actor and the message — the same road, recipients and best-effort delivery as the
   `typing` event. Sent, edited and deleted-for-everyone all announce; a refused event is dropped (the screens read
   themselves when they come back) and never fails the send.
2. **The screens treat the live event exactly as they treat a push**: the listener calls `MessengerScreens.Arrived`,
   so the same coalescing, the paused-when-not-in-front rule and the same read (a pull-down's) apply. Typing keeps its
   own path (it draws the indicator, it does not reload).
3. **Push remains the closed app's road**, unchanged: the signal, the id-only payload, the tray notification. Neither
   road replaces the other; a screen only ever reacts to the one that can reach it.
4. **Clients parse the event defensively** (`MessageEvent.Parse`): a wrong name, another event of a newer module, or a
   malformed payload is ignored, never thrown.

## Consequences

- A reply appears in an open thread without a pull, on every platform the screens run on, with no push involved.
- The app needs nothing beyond the new package versions: its live-events bridge already forwards every module event by
  name and payload (`IMessengerLiveEvents`).
- The `message` event is ephemeral by design: nothing is stored, so a client that missed it (app closed, hub down)
  loses nothing — the signal and the next read carry the message.
- The test installation's push faults are diagnosed separately (production APNs key, the Android distributor pointed
  at the installation's own push server); they affect closed-app notifications only.
