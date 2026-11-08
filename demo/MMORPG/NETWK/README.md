# NETWK — slice-1 wire contract and client

**Owner:** `mmo-shard` · design: [doc/design/SHARD/README.md](../doc/design/SHARD/README.md) §3–4

| Path | What |
|---|---|
| `Mmorpg.Netwk.Contracts/` | C# single source: `MoveCmd` (`[ReplicatedMessage]`), login DTOs, session kinds |
| `catalog.json` | the shard's catalog, dumped headless (`Mmorpg.Shard --dump-catalog`) |
| `ts/` | `@mmorpg/netwk`: `src/gen/catalog.gen.ts` (typhon-codegen) + `NetClient` (`src/index.ts`) |

## Run a shard locally (one command)

From the repository root:

```bash
dotnet run --project demo/MMORPG/SHARD/Mmorpg.Shard -c Release
```

Defaults: world `demo/MMORPG/TERRA/generated/bundles/dev-8k-seed1`, ASSET `demo/MMORPG/ASSET/build/assets` at the version `catalogue.json`
points to (pinned for the run), HTTP and WebSocket on `http://localhost:5400` (`/auth/login`, `/ws`, `/typhon/catalog.json`), bots on
`tcp://127.0.0.1:5401`, 30 Hz, spawn at the bundle's first town. The startup line prints the world, the catalogue and the network settings.

| Option | Default | |
|---|---|---|
| `--world <dir>` | dev-8k-seed1 | TERRA bundle |
| `--assets <dir>` | ASSET/build/assets | ASSET published directory |
| `--catalogue <N>` | 0 = follow `catalogue.json` | pin `catalogue-<N>.json` |
| `--port <p>` | 5400 | HTTP/WS; bots use `--bot-port` (default p + 1) |
| `--bot-tokens <n> <file>` | — | issue n bot tokens for BOTRS |
| `--tolerance <m>` | 0.5 | motion tolerance near; bands ×2/×4/×8 beyond 30/60/120 m (Loïc's pick) |
| `--band-tol on\|off` | on | bands multiply tolerance ×2/×4/×8 (#1615) |
| `--bands on\|off` | on | distance bands at all |
| `--heading-tol <deg>` | 5 | heading deadband |
| `--bot-radius <m>` | 64 | bot interest radius (player: 160) |

Bots: `dotnet run --project demo/MMORPG/BOTRS/Mmorpg.Botrs -c Release -- --tokens <file> [--count N] [--seconds S]`.

## Client (`@mmorpg/netwk`)

```ts
import { login, NetClient, sha256Hex } from '@mmorpg/netwk';

const info = await login('http://localhost:5400', 'Aria');           // tickRateHz, motorParams, bundle, catalogueVersion
const net = await NetClient.connect({
  login: info,
  loaded: { bundleId, bundleBuild, catalogueVersion, motorParamsHash: await sha256Hex(info.motorParams) },  // what YOU loaded
  heightAt: (x, z) => groundAt(x, z),                                // terrain height for grounded remotes (#1616)
  onSelf: (hero) => reconcile(hero),                                  // exact MoverState + lastSeq + queueDepth + repeats
  onFrame: (remotes) => upload(remotes.store),                        // entered / updated / left lists, segment ring
});
const seq = net.sendMove({ forward: 1, strafe: 0, buttons: 0, fx, fz }); // once per client tick; typed, zero allocation
net.remotes!.positionAt(slot, tick, frac, out);                      // interpolate at YOUR τ; y from heightAt when grounded
```

- A mismatch between `loaded` and the login (bundle, catalogue, MotorParams) refuses the connect. So does a stale `src/gen` (catalog hash, 1007).
- **Reconnect:** `reconnect: 'resume'` makes the SDK reconnect after a link drop (first try ≥ 0.5 s, doubling to 10 s, 8 tries), presenting the
  session's resume token, so the SAME body comes back. `onSession('resumed' | 'new', hero)` fires on each later session's first SELF: reset
  prediction (seqs restart, `ackSeq` 0) and take the hero from it. `onClosed(code)` then means the client is done: **4101** (`CLOSE_UNKNOWN_TOKEN`)
  = the shard no longer knows the login (grace expired and the body retired, or the shard restarted), so log in again for a new body at the town
  spawn; 1000 = `close()`. `sendMove` returns `SEND_NOT_CONNECTED` (−2) with no open session and `SEND_SESSION_PENDING` (−3) between a later
  session's WELCOME and its `onSession`, and never throws.
- **Resume by hand:** `node ts/scripts/cut-relay.mjs --target <shard port>` relays on target + 2 (target + 1 is the shard's bot port) with a
  control endpoint on target + 9: `curl http://127.0.0.1:<control>/cut` resets every relayed connection (link-dead, so resumable).
- **Reconcile on `hero.ackSeq`** (the last input the server stepped), never on `hero.lastSeq` (received, possibly still queued).
- Regenerate after any contract change: dump the catalog, then `npm run codegen` in `ts/`.
- Live tests: `SHARD_URL=http://127.0.0.1:5400 vitest run test/live.smoke.test.ts` (needs a few bots running, for remotes), `test/live.resume.test.ts` (a local TCP relay is reset mid-session; resume must return the same body) and `test/live.facing.test.ts` (~100 bots: remote fields stay live after the store grows).
