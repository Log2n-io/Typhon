import { beforeEach, describe, expect, it } from 'vitest';
import { CloseCode, ReconnectingClient, reconnectRule, ReconnectRule } from '../src/index.js';
import { goldenJson } from './golden-support.js';
import { FakeSocket, FakeTimers, kickMessage, welcomeMessage } from './net-support.js';

/*
 * reconnect (#1751): the reconnect contract the three SDKs share — what each close code decides, and scripted connection
 * sequences with what the client reports. The .NET tests write it from a reviewed table; this core replays it through
 * ReconnectingClient over FakeSocket, running each backoff and handshake deadline to completion on FakeTimers.
 */

interface ScenarioJson {
  readonly name: string;
  readonly attempts: readonly (readonly string[])[];
  readonly events: readonly string[];
}

interface ReconnectJson {
  readonly closeCodes: readonly { readonly code: number; readonly rule: string }[];
  readonly scenarios: readonly ScenarioJson[];
}

const vector = goldenJson('reconnect') as ReconnectJson;

// Long enough for any backoff of these short scenarios, and for the 5 s handshake deadline.
const RUN_OUT_MS = 60_000;

function replay(attempts: readonly (readonly string[])[]): string[] {
  const timers = new FakeTimers();
  const events: string[] = [];
  let closing = 0;
  const client = new ReconnectingClient({
    url: 'wss://example.test/typhon',
    socket: (url, protocols) => new FakeSocket(url, protocols),
    timers,
    now: () => timers.now,
    backoff: { initialMs: 100, jitter: 0, random: () => 0 },
    onReconnect: () => events.push(`close ${closing} retry`),
    onGiveUp: (close) => events.push(`close ${close.code} stop`),
    handlers: {
      onWelcome: () => events.push('open'),
      onClose: (close) => {
        closing = close.code;
      },
    },
  });

  client.start();
  attempts.forEach((script, index) => {
    expect(FakeSocket.opened, 'the client attempted the scripted connection').toHaveLength(index + 1);
    const socket = FakeSocket.latest;
    socket.open();
    for (const action of script) {
      const [verb, argument] = action.split(' ');
      const code = Number(argument);
      switch (verb) {
        case 'welcome':
          socket.deliver(welcomeMessage());
          break;
        case 'close':
          // 1006 is what a socket reports when no close frame arrived: not a clean close.
          socket.serverClose(code, '', code !== 1006);
          break;
        case 'kick':
          socket.deliver(kickMessage(code, 'scripted'));
          socket.serverClose(CloseCode.Normal, '');
          break;
        case 'kick-only':
          socket.deliver(kickMessage(code, 'scripted'));
          break;
        case 'silent':
          break;
        default:
          throw new Error(`unknown action ${action}`);
      }
    }

    timers.advance(RUN_OUT_MS);
  });

  expect(FakeSocket.opened, 'the client attempted a connection the scenario does not script').toHaveLength(
    attempts.length,
  );
  client.stop();
  return events;
}

describe('reconnect golden vector', () => {
  beforeEach(() => {
    FakeSocket.reset();
  });

  it('decides every close code as the vector says', () => {
    const rules: Record<string, ReconnectRule> = {
      reconnect: ReconnectRule.Reconnect,
      never: ReconnectRule.Never,
      application: ReconnectRule.Application,
    };
    for (const { code, rule } of vector.closeCodes) {
      expect(reconnectRule(code), `close code ${code}`).toBe(rules[rule]);
    }
  });

  for (const scenario of vector.scenarios) {
    it(`reports what the vector says: ${scenario.name}`, () => {
      expect(replay(scenario.attempts)).toEqual(scenario.events);
    });
  }
});
