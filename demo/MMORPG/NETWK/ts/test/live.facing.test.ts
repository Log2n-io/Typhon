// Live check (manual, needs a running shard with ~100 wandering bots; skipped unless SHARD_URL is set): remote fields must stay live after the SDK
// store grows. A view taken once froze every remote at its first yaw (mmo-clint, 2026-11-08); wanderers turn every 2–8 s, so yaws must change.
import { describe, expect, it } from 'vitest';
import { login, NetClient, sha256Hex } from '../src/index.js';

const url = process.env['SHARD_URL'];

describe.skipIf(url === undefined)('Remotes stay live as the store grows', () => {
  it('remote yaws follow the wanderers\' turns', async () => {
    const info = await login(url!, `facing${Date.now() % 100000}`);
    const client = await NetClient.connect({
      login: info,
      loaded: {
        bundleId: info.bundleId,
        bundleBuild: info.bundleBuild,
        catalogueVersion: info.catalogueVersion,
        motorParamsHash: await sha256Hex(info.motorParams),
      },
      heightAt: () => 0,
    });

    const yaws = new Map<number, Set<number>>();
    const until = Date.now() + 12_000;
    while (Date.now() < until) {
      const r = client.remotes!;
      const s = r.store;
      for (let i = 0; i < s.liveCount; i++) {
        const slot = s.live[i]!;
        const netId = s.netIds[slot]!;
        if (netId === r.heroNetId) {
          continue;
        }

        let set = yaws.get(netId);
        if (set === undefined) {
          set = new Set();
          yaws.set(netId, set);
        }

        set.add(r.yawOf(slot));
      }

      await new Promise((resolve) => setTimeout(resolve, 100));
    }

    client.close();
    const seen = [...yaws.values()];
    const turned = seen.filter((s) => s.size > 1).length;
    console.log(`remotes ${seen.length}, with ≥ 2 distinct yaws: ${turned}, store capacity ${client.remotes!.store.capacity}`);
    expect(seen.length).toBeGreaterThan(20);
    expect(turned / seen.length).toBeGreaterThan(0.5);
  }, 20000);
});
