// Live resume smoke (manual, needs a running shard; skipped unless SHARD_URL is set). A local TCP relay in front of the shard is reset mid-session
// (RST, a link that dies, not a goodbye): NetClient with reconnect 'resume' must come back on the SAME body and report onSession('resumed').
import net from 'node:net';
import { describe, expect, it } from 'vitest';
import { login, NetClient, SEND_NOT_CONNECTED, SEND_SESSION_PENDING, sha256Hex } from '../src/index.js';

const url = process.env['SHARD_URL'];

describe.skipIf(url === undefined)('NetClient resume against a live shard', () => {
  it('a reset link resumes into the same body', async () => {
    const target = new URL(url!);
    const sockets = new Set<net.Socket>();
    const relay = net.createServer((client) => {
      const server = net.connect(Number(target.port), target.hostname);
      sockets.add(client);
      sockets.add(server);
      client.pipe(server);
      server.pipe(client);
      const drop = (): void => {
        sockets.delete(client);
        sockets.delete(server);
      };
      client.on('error', drop);
      server.on('error', drop);
      client.on('close', drop);
      server.on('close', drop);
    });
    await new Promise<void>((r) => relay.listen(0, '127.0.0.1', r));
    const relayPort = (relay.address() as net.AddressInfo).port;

    const info = await login(url!, `resume${Date.now() % 100000}`);
    info.wsUrl = `ws://127.0.0.1:${relayPort}/ws`;
    const sessions: string[] = [];
    const closed: number[] = [];
    const client = await NetClient.connect({
      login: info,
      loaded: {
        bundleId: info.bundleId,
        bundleBuild: info.bundleBuild,
        catalogueVersion: info.catalogueVersion,
        motorParamsHash: await sha256Hex(info.motorParams),
      },
      heightAt: () => 0,
      reconnect: 'resume',
      onSession: (kind) => sessions.push(kind),
      onClosed: (code) => closed.push(code),
    });

    const until = async (cond: () => boolean, what: string): Promise<void> => {
      const deadline = Date.now() + 8000;
      while (!cond()) {
        if (Date.now() > deadline) {
          throw new Error(`timed out: ${what}`);
        }

        await new Promise((r) => setTimeout(r, 20));
      }
    };

    // Walk a little, then stop, so the body is at rest when the link dies.
    for (let i = 0; i < 5; i++) {
      client.sendMove({ forward: 1, strafe: 0, buttons: 0, fx: 0, fz: -1 });
      await new Promise((r) => setTimeout(r, 33));
    }

    const stop = client.sendMove({ forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 });
    await until(() => client.hero.ackSeq === stop && client.hero.vz === 0 && client.hero.queueDepth === 0, 'stopped');
    const before = { x: client.hero.x, z: client.hero.z };

    for (const s of sockets) {
      s.resetAndDestroy();
    }

    // A client keeps calling sendMove every tick through the gap: it must never throw, and answers SEND_NOT_CONNECTED while no session is open.
    let notConnected = 0;
    const deadline = Date.now() + 8000;
    while (sessions.length === 0 && Date.now() < deadline) {
      const r = client.sendMove({ forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 });
      expect(r === SEND_NOT_CONNECTED || r === SEND_SESSION_PENDING || r > 0).toBe(true);
      notConnected += r === SEND_NOT_CONNECTED ? 1 : 0;
      await new Promise((resolve) => setTimeout(resolve, 33));
    }

    expect(notConnected).toBeGreaterThan(0);
    await until(() => sessions.length > 0, 'a new session');
    expect(sessions).toEqual(['resumed']);
    expect(closed).toEqual([]);
    expect(client.hero.x).toBe(before.x);
    expect(client.hero.z).toBe(before.z);

    // And it keeps working: a new input is stepped and acknowledged on the resumed session.
    const seq = client.sendMove({ forward: 0, strafe: 0, buttons: 0, fx: 0, fz: -1 });
    await until(() => client.hero.ackSeq === seq, 'ack on the resumed session');

    client.close();
    relay.close();
    expect(closed).toEqual([1000]);
  }, 20000);
});
