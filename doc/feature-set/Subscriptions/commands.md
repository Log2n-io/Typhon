---
uid: feature-subscriptions-commands
title: 'Commands & Acknowledgements'
description: 'Typed client intents checked on the transport thread (budget, rate, role, pre-check), drained into the next tick per session and in order; TryResolve scoped to what the session holds; every refusal answered.'
---

# Commands & Acknowledgements
> Intents in, validated where it is cheap, applied where the state is, and always answered.

**Status:** ✅ Implemented · **Visibility:** Public · **Level:** 🔵 Core · **Category:** [Subscriptions](./README.md)

## 🎯 What it solves

Client input is untrusted, bursty and concurrent with the simulation. It has to reach systems typed and in order, without a network thread
touching the world; abuse has to be bounded before it costs the tick; and a predicting client has to learn which of its commands were
refused, not just that time passed.

## ⚙️ How it works (in brief)

- **Declaration.** `subs.Command<T>(c => …)` over an `unmanaged` struct with sequential or explicit layout and no `bool` or `char` in any field, nested
  structs included (use `byte`/`ushort`): `Rate(perSecond, burst)`, `Roles(…)` (none = every role),
  `Coalesce(LatestPerSession)` for "only the newest counts" intents, `Precheck(in T → bool)` for stateless validation,
  `WhileHeld(Reject)` for an intent that is stale once a paused engine resumes, `OffTick(handler)` for a control command handled on the receive
  thread instead of in a tick (requires explicit `Roles`), `Field`/`Ignore` for codecs. Every public field
  travels; one with no default codec must be declared. Attributes on the struct can declare codecs instead
  ([Replication by attributes](replication-attributes.md)).
- **On the transport thread**, per message: the session's inbound byte budget, then per command the wire, the role, the type's rate and the
  pre-check. What passes is framed into the session's inbound ring — except a latest-wins command, which replaces the session's previous one of
  its type where it is written, so a paused or stalled engine resumes on the newest intent, never the oldest.
- **In the tick**: the Engine-Pre drain moves every ring into typed buffers. `ctx.Subscriptions.Commands<T>()` enumerates them, per session
  and in order; `TryGetLatest(session, out cmd)` for coalesced types. A command is visible for exactly the tick it was drained into (SUB-08).
- **Entity references** are netIds. `TryResolve(session, netId, out entity)` succeeds only for an entity the session **holds** — in its view
  as last sent, or its controlled entity (SUB-26). `TryResolveAny` checks liveness only, for trusted tools.
- **Acknowledgements.** Every refused command is answered in the session's next frame's `ACKS` block — `RATE_LIMITED` (rate or budget),
  `FORBIDDEN` (role), `REJECTED` (pre-check, or your `Reject(cmd, reason)`), `REGION_INVALID`, `PAUSED` (a `WhileHeld(Reject)` command sent while
  the engine is held — one hold's refusals arrive as one run: `PAUSED` on the first seq, `PAUSED_THROUGH` (7) on the last), or an application reason (128–255) — and `SELF.lastSeq` settles everything the tick drained (SUB-27). When the session's
  inbound ring is full, the command it refused and every later queued command until the next tick are answered as one run: `RATE_LIMITED` on
  the first seq, `RATE_LIMITED_THROUGH` (8) on the last.

## 💻 Usage

```csharp
subs.Command<Attack>(c => c.Roles(SessionRole.Player).Rate(4, burst: 4));

foreach (ref readonly var cmd in ctx.Subscriptions.Commands<Attack>())
{
    if (!ctx.Subscriptions.TryResolve(cmd.Session, cmd.Value.Target, out var target))
    {
        ctx.Subscriptions.Reject(cmd, AckReasons.Rejected);
        continue;
    }
    // validate against the world, then apply
}
```

| Setting | Default | Effect |
|---|---|---|
| `SubscriptionsOptions.IngressBytesPerSecond` | **required** with commands | Each session's inbound budget (≥ `ClientMessageBytes`); a `COMMANDS` message over it is refused whole, each command `RATE_LIMITED` |
| `SubscriptionsOptions.ClientMessageBytes` | 1 KiB | Largest client message; bigger closes with 1009 |
| `AbuseWindow` / `AbuseRefusalsPerWindow` / `AbuseWindows` | 1 s / 64 / 3 | Refused commands (budget, rate, role) past the threshold for that many adjacent windows close the session with 1008 |
| `IngressRingBytes` | 4 KiB | Per-session inbound ring; once full, it refuses the rest of the tick's queued commands, counted and answered as one `RATE_LIMITED` run |

**Off-tick commands** reach the application while the engine is paused — a tick drains commands, so a paused engine would never hear a
client's "resume" otherwise:

```csharp
subs.Command<ResumeGame>(c => c
    .Roles(SessionRole.Player)                                   // required: an off-tick command is never open to every role
    .OffTick((SessionId session, in ResumeGame cmd) => runtime.Resume()));
```

The handler runs on the transport thread that received the command, after its role, rate and pre-check. It may only call the runtime's
non-blocking controls (`RequestPause`, `Resume`, `Step` without awaiting, `TimeScale`); it must not block, touch the database or session state.
Its seq settles `lastSeq` with the next frame; a handler that throws is answered `REJECTED`.

## ⚠️ Guarantees & limits

- **Semantic validation is the system's** — range, cooldowns, ownership: the state it must agree with is the world's.
- **A malformed message closes the session** (1007, or 1002 for framing) and delivers none of its commands, even the valid ones before the
  fault.
- **A session places at most 8 transport-side refusals per tick** in the shared acknowledgement log, so one client cannot crowd out others'
  acknowledgements; beyond, refusals are acknowledged by the following ticks and `lastSeq` waits for them — a refused command is never read as
  applied. Frames are built by ticks, so refusals decided while the
  engine is held reach the client with the first frame after the hold.
- The built-in `ClientRegion` command (a `ClientRegion` profile's footprint) is rate-limited to 5 Hz and coalesced.
- **`PING`s are capped too:** at most 4 × the declared keepalive rate (16 a second at the default 4 Hz) are answered; one past that, or over the
  byte budget, gets no `PONG` and counts towards the abuse rule (its acknowledgement is still recorded), so a ping flood is closed with 1008 like a
  command flood. A client at the declared rate never meets the cap ([#1025](https://github.com/Log2n-io/Typhon/issues/1025)).

## 🧪 Tests

- [IngressDrainTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Runtime/Subscriptions/IngressDrainTests.cs) — order, coalescing, rate, roles
- [TryResolveTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Runtime/Subscriptions/TryResolveTests.cs) — resolves exactly what the session holds, per observer shape
- [IngressHardeningTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Runtime/Subscriptions/IngressHardeningTests.cs) — budget, acknowledgements, the refusal share, the 1008 close
- [ClientInputFuzzTests](https://github.com/Log2n-io/Typhon/blob/main/test/Typhon.Engine.Tests/Runtime/Subscriptions/ClientInputFuzzTests.cs) — mutated client messages through the real path (20 k per CI run, 1 M nightly)

## 🔗 Related

- Concept: [Client command](xref:concept-client-command)
- [Owner state](owner-state.md) · [Backpressure & budgets](backpressure-budgets.md)
