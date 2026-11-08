// Live smoke (manual, needs a running shard: see NETWK/README.md): login, connect, walk, read SELF and remotes. Skipped unless SHARD_URL is set.
import { describe, expect, it } from 'vitest';
import { login, NetClient, sha256Hex } from '../src/index.js';

const url = process.env['SHARD_URL'];

describe.skipIf(url === undefined)('NetClient against a live shard', () => {
  it('logs in, walks, and sees SELF and remotes', async () => {
    const info = await login(url!, `smoke${Date.now() % 100000}`);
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

    let last = 0;
    for (let i = 0; i < 30; i++) {
      last = client.sendMove({ forward: 1, strafe: 0, buttons: 0, fx: 0.6, fz: -0.8 });
      await new Promise((r) => setTimeout(r, 33));
    }

    const deadline = Date.now() + 5000;
    while (client.hero.lastSeq !== last && Date.now() < deadline) {
      await new Promise((r) => setTimeout(r, 20));
    }

    expect(last).toBeGreaterThan(0);
    expect(client.hero.lastSeq).toBe(last);
    expect(client.hero.hasState).toBe(true);
    expect(client.hero.fx).toBeCloseTo(0.6, 5);
    expect(client.remotes!.store.liveCount).toBeGreaterThan(1);
    console.log(
      `hero x ${client.hero.x} z ${client.hero.z} queueDepth ${client.hero.queueDepth} repeats ${client.hero.repeats}; ` +
        `remotes ${client.remotes!.store.liveCount}; in ${client.bytesIn} B / ${client.messagesIn} msgs`,
    );
    client.close();
  }, 15000);

  it('refuses to connect on a catalogue mismatch', async () => {
    const info = await login(url!, `smokeb${Date.now() % 100000}`);
    await expect(
      NetClient.connect({
        login: info,
        loaded: { bundleId: info.bundleId, bundleBuild: info.bundleBuild, catalogueVersion: info.catalogueVersion + 1, motorParamsHash: '' },
        heightAt: () => 0,
      }),
    ).rejects.toThrow(/refusing to connect/);
  });
});
