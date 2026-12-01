import type { PlayerNotice } from './notices';
import {
  archetypeOf,
  Capabilities,
  CommandQueue,
  CommandRefused,
  DebugGrid,
  DebugSubType,
  FrameApplier,
  NOT_FOUND,
  PingScheduler,
  PushGeometry,
  PushShape,
  ReconnectingClient,
  RegionSender,
  slotOf,
  StreamRecorder,
  TickFlags,
  WireReader,
  type AggregateGrid,
  type Clock,
  type Connection,
  type EventRecord,
  type FieldValues,
  type MessagePlan,
  type SessionInfo,
  type WorldStore,
} from '@typhondb/client';
import { hullInRadiusM } from './replication-stats';
import { realmViewOf, type RealmView } from './realm-view';
import { REASON_NOT_SENT } from '../app/travel';
import { MARKET_ANSWER_MS, marketWire, type MarketCommand } from './market';
import { MISSION_ANSWER_MS } from './missions';
import { PendingSeqs } from './pending-seqs';
import { TIP_ANSWER_MS } from './wallet';
import { phaseOf, type HordeRadar, type HordeRally, type HordeStatus } from './horde';

/**
 * Where the client's world comes from. The renderer and the UI only ever see the SDK's store, clock and aggregate grid;
 * a source fills them. Today that is the mock server; at M1 it is a Typhon Subscriptions v2 connection.
 */

export interface SourceStats {
  readonly name: string;
  readonly running: boolean;
  readonly ticksApplied: number;
  readonly lastTick: number;
  readonly viewComplete: boolean;
  /** Estimated wire bytes per second over the last second. */
  readonly wireBytesPerSec: number;
  /** Main-thread time spent applying the last frame into the store. */
  readonly applyMs: number;
  /** Server-side figures when the source can report them (the mock can; a real server sends `STATS`). */
  readonly server: {
    readonly simMs: number;
    readonly replicationMs: number;
    readonly watched: number;
    readonly effectiveRadius: number;
    readonly worldEntities: number;
  } | null;
  /**
   * What this session costs the server, and what the link between them is doing (CLI3D-06). `null` when the source
   * cannot say — the mock, which has no session.
   *
   * **Every figure here is the SERVER's or the link's, never the client's opinion of them.** `outBytesPerSec` is the
   * session-scoped `STATS` metric, not {@link wireBytesPerSec}, which is this client's own estimate over arrival times:
   * the two are shown side by side deliberately, because a gap between them is a fact worth seeing.
   */
  readonly session: SessionCost | null;
}

/** What one session costs the server, from server-authoritative metrics and the link's own counters. */
export interface SessionCost {
  /** Round trip from the `PING` loop, milliseconds; 0 before the first `PONG`. */
  readonly rttMs: number;
  /** `typhon.session.outBytesPerSec` — what the server says it is sending THIS session. */
  readonly outBytesPerSec: number;
  /** `typhon.session.skippedFrames` — frames the server chose not to send this session (a counter, not a rate). */
  readonly skippedFrames: number;
  /** `typhon.session.droppedCommands` — commands the server refused, rate limiting included. */
  readonly droppedCommands: number;
  /** Region requests this client sent, held back as not worth sending, and had refused. */
  readonly regionsSent: number;
  readonly regionsSuppressed: number;
  readonly regionsRejected: number;
}

/** Receives events as frames are applied, after enters and updates and before leaves (`03-wire-protocol.md` § 5). */
export interface EventSink {
  /**
   * A hit. A netId of 0 is an end the client does not know; `hpAfter` is the target's health fraction after the hit; `crit` whether it was a critical
   * (crafting-catalog.md § 9.3), the one part of the roll a player reads.
   */
  onAttack(
    tick: number,
    attackerNetId: number,
    targetNetId: number,
    damage: number,
    hpAfter: number,
    crit: boolean,
  ): void;
  /**
   * Something said within earshot (SWG-09).
   *
   * A session receives these only for speakers near its own viewpoint — 50 m, the range SWG's `/say` carried — and only
   * in its own realm. So a quiet view is the routing working, not the feature missing.
   */
  onChat(tick: number, speakerNetId: number, text: string): void;
  /**
   * A move of credits or items that concerns this player, told by the server on the tick it is written (`PlayerNotice`). The
   * client never reads the ledger: this is the only way it hears of a drop, a tip or a sale.
   */
  onNotice?(notice: PlayerNotice): void;
  /** A mail arrived for this session's character (`MailNotice`, mail.md § 3): the inbox is read again. */
  onMail?(mail: MailArrival): void;
  /** A /tell, heard from `other` — or this player's own, sent to `other` (`outgoing`). */
  onWhisper?(other: string, text: string, outgoing: boolean): void;
  /** A horde's status (horde.md § 4), heard by every session on change. */
  onHorde?(status: HordeStatus): void;
  /** The rally point told to this character once it answered a horde, and its commitment's state after. */
  onRally?(rally: HordeRally): void;
  /** Where the raiders are (horde.md § 10), every few seconds of a raid. */
  onRadar?(radar: HordeRadar): void;
  /** A potion drunk by a body this session knows (`Healed`, crafting-catalog.md § 5.4): the health it gave. */
  onHeal?(tick: number, netId: number, amount: number): void;
}

/** What a `MailNotice` says: the mail, its kind, the unread count with it, who sent it (empty for the game), its subject. */
export interface MailArrival {
  readonly mail: string;
  readonly kind: number;
  readonly unread: number;
  readonly from: string;
  readonly subject: string;
}

/** A simulated network link: the mock has one, a real connection does not. */
export interface LatencyControl {
  setLatency(latencyMs: number, jitterMs: number): void;
}

/**
 * What the server says about this session's replication, from the `DEBUG` block (CLI3D-03).
 *
 * This is the engine's own account, not the client's: {@link geometry}`.radiusM` is the radius the session is **served**
 * after any clamp, and its window is the cells actually delivered — which is the whole point of drawing it. Both objects
 * are rewritten in place as frames arrive, so a reader compares `version` rather than identity.
 */
export interface DebugView {
  /** The replication grid, or `null` before the session's first frame. */
  readonly grid: DebugGrid | null;
  /** The session's shape and delivered cells, or `null` while the server has sent none. */
  readonly geometry: PushGeometry | null;
}

/** The one retained {@link DebugView} a source rewrites; readers only ever see it through the readonly face. */
interface MutableDebugView {
  grid: DebugGrid | null;
  geometry: PushGeometry | null;
}

/**
 * The movement classes the server grants, mirroring `SpeedClasses` on the server.
 *
 * Mirrored rather than read from the catalog because the catalog carries the FIELD (`speedClass`, a `u8`) and not its
 * admissible values — so this is the one place the client's idea of them lives, and a value the server does not grant is
 * refused and counted rather than silently clamped.
 */
/** `TickControl.action`, the server's own values (`TatooineReplication.cs`). */
const TICK_CONTROL_PAUSE = 1;
const TICK_CONTROL_RESUME = 2;
const TICK_CONTROL_STEP = 3;
const TICK_CONTROL_SCALE = 4;

/**
 * Whether the page was served from the server's own box. The server makes a god session from a loopback address an operator, the one role that may
 * send `TickControl`; this is the client's matching guess, so it offers the controls only where the server will take them. A guess, not the
 * authority: behind a proxy on the same box the server sees loopback for every viewer, and it is the server's role check that decides.
 */
const PAGE_ON_SERVER_BOX =
  typeof window !== 'undefined' && ['localhost', '127.0.0.1', '[::1]', '::1'].includes(window.location.hostname);

/**
 * The server commands a {@link MarketCommand} is sent as (`marketWire`'s names), looked up in the catalog at bind. A name missing here is never sent: the
 * store says "Not sent" and the server hears nothing — the inventory window's moves were lost so on their first live run (client.md C43), which
 * `market-wire-names.test.ts` now checks for every kind.
 */
export const MARKET_COMMAND_NAMES: readonly string[] = [
  'MarketList',
  'MarketCancel',
  'MarketBuy',
  'MarketCollect',
  'SellToVendor',
  'BuyStandard',
  'Equip',
  'Unequip',
  'CraftStart',
  'CraftExperiment',
  'CraftEnhance',
  'CraftFinish',
  'RepairItem',
  'SalvageItem',
  'RefineItems',
  'PackItem',
  'UnpackItem',
  'MoveItem',
  'DiscardItem',
  'ConsumeItem',
  'SortItems',
  'ReadMail',
  'DeleteMail',
  'TellPlayer',
  'AnswerCall',
  'PlaceInstallation',
  'CollectInstallation',
  'PayUpkeep',
  'PickUpInstallation',
  'CreateWaypoint',
  'DeleteWaypoint',
  'SetActiveWaypoint',
];

export const SpeedClass = {
  stop: 0,
  walk: 1,
  run: 2,

  /** Riding a swoop: granted only while the server has the avatar on one (`SetMount`). */
  swoop: 3,
} as const;

export interface DataSource {
  start(): void;
  dispose(): void;
  /**
   * Round trip from the `PING` loop in milliseconds, or 0 before the first `PONG`.
   *
   * <b>On the source rather than only inside {@link cost}, because a sub-tick intent needs it to mean anything.</b> The
   * clock's tick grid is anchored on the ARRIVAL of each tick's frame, so it sits one downlink behind the server's own
   * boundaries; half of this is the usual estimate of that downlink, and without it every phase a client sends is short
   * by `delay / period`. {@link cost} is a display surface that may be absent, and this is arithmetic.
   */
  readonly rttMs: number;
  /**
   * Whether this session may control the server's clock — {@link setPaused}, {@link step}, {@link setTimeScale}. Live: the catalog declares
   * `TickControl` and the page is served from the server's own box, which is what the server makes an operator (`TatooineReplication.Admit`).
   */
  readonly canPause: boolean;
  /** Whether {@link step} and {@link setTimeScale} do anything: a live operator. The mock pauses only. */
  readonly canStep: boolean;
  /**
   * Whether the world is held: live, the server's `PAUSED` flag as the SDK clock tracks it (whoever paused it — this client, another operator or
   * the Workbench); the mock, its own pause. Polled per frame.
   */
  readonly worldPaused: boolean;
  /** The server's time scale as its tick period shows it (0.25 slow motion, 1 the configured rate); 1 for the mock. Polled per frame. */
  readonly worldTimeScale: number;
  /**
   * The store this source fills, when it owns one. A live connection does: only the server's catalog can size a store,
   * and it arrives after the app is up — so the app adopts this once it appears, and again after a reconnect to a server
   * whose catalog moved. A source that fills the world it was handed reports that same world here.
   */
  readonly world: WorldStore | null;
  /** The far tier's counts for {@link world}, or `null` when the session has no aggregate grid. */
  readonly grid: AggregateGrid | null;
  /**
   * The realm the session is in, or `null` in none — the scene the renderer must be drawing.
   *
   * <b>An accessor the app polls, not a callback it subscribes to.</b> The SDK's `onRealmChanged` fires inside
   * `applier.apply()`, on the tick path: building a scene there would put the cost of a terrain swap inside the
   * decode, and a throw would take the session down with it. So a source derives this once per change and the app
   * notices it the way it already notices a new store — one reference compare at the top of the frame
   * (`ClientApp.adoptSourceWorld`, whose comment explains why there is no other right moment).
   */
  readonly realm: RealmView | null;
  /**
   * How many `RESET` frames this source has applied — a counter the app compares, never a callback.
   *
   * <b>{@link realm} does not cover it.</b> A realm change is one of the ways the store is emptied; a reconnect, a
   * profile switch and a variant switch are the others, and none of them moves the realm. Spectating an entity in the
   * realm the session is already in is exactly that case: every netId the app holds is invalidated and nothing in
   * {@link realm} moves. Polled for the same reason as {@link realm} — the SDK raises it on the tick path.
   */
  readonly resetCount: number;
  /**
   * The near tier's radius the source is actually being served, in metres, or 0 when it is not known yet.
   *
   * Its own accessor because the renderer reads it EVERY frame, and {@link stats} is a snapshot that allocates.
   */
  readonly effectiveRadiusM: number;
  /**
   * What the server reports about this session's replication, or `null` when the source cannot say — the mock, or a
   * live session the server did not grant the `DEBUG` cap.
   */
  readonly debug: DebugView | null;
  /** The god camera's region of interest: a ground point and a radius (the built-in `ClientRegion` command). */
  setRegion(x: number, z: number, radius: number): void;
  /** Asks the server to hold (true) or resume (false). An ask: {@link worldPaused} says what happened. */
  setPaused(paused: boolean): void;
  /** Asks the server to run `ticks` more ticks and hold again. */
  step(ticks: number): void;
  /** Asks the server to run at `scale` × its configured rate. */
  setTimeScale(scale: number): void;
  /** Whether {@link viewRealm} does anything: a live session whose catalog declares the command. */
  readonly canViewRealm: boolean;
  /**
   * Asks the server to put this session in another realm. The answer is a `RESET|REALM` frame, or an `ACKS` refusal.
   *
   * <b>An ask, not a move.</b> The server decides — a realm that does not exist, or a session that is a player's rather
   * than a camera's, is refused — so nothing here may assume the realm changed.
   */
  viewRealm(realmId: number): void;
  /** Whether {@link spectate} does anything: a live session whose catalog declares the command. */
  readonly canSpectate: boolean;
  /**
   * Asks the server to anchor this session on an entity, so the session follows it wherever it goes; 0 releases.
   *
   * <b>An ask, not a move</b>, like {@link viewRealm}: a netId the session was never shown, and a player's session
   * rather than a camera's, are refused. Accepted, the answer is a `RESET` — the session's profile changed — which may
   * or may not carry a new realm.
   */
  spectate(netId: number): void;
  /**
   * The netId this source last asked to ride, or 0. What the client BELIEVES, which is the only thing it can report:
   * the anchor itself lives on the server and reaches the client as the shape of what it is served.
   */
  readonly spectatingNetId: number;
  /**
   * The netId of the entity this session controls, from the `SELF` block, or 0.
   *
   * <b>This is how a ride survives its own `RESET`.</b> Anchoring the session re-sends the whole view, and netIds are
   * allocated densely per view, so the subject almost never keeps the id the viewer clicked. The server names it in
   * `SELF` — that is what `Control` is for — so the client re-finds its subject by being told rather than by guessing.
   */
  readonly selfNetId: number;
  /**
   * Whether this session may send the movement and targeting intents: a `player` whose catalog declares them (A9).
   *
   * <b>False for the god camera, and the engine is what says so.</b> The intents are declared `Roles(SessionRole.Player)`,
   * so a spectator's are refused on the wire before any system sees them — this flag is how the client avoids sending
   * what it knows will be refused, not a second opinion about who may play.
   */
  readonly canPlay: boolean;
  /**
   * An owner-only field of the controlled entity (the `SELF` block, W17), or `NaN` when none has arrived.
   *
   * <b>`NaN` is the answer, not an error.</b> These are per-player stats — A14 uses `walkMps` and `runMps` to predict the
   * avatar's own movement — and a client that guessed a speed instead of declining to predict would drift without bound for
   * as long as the player walked. Callers must test it.
   *
   * @param name The field's catalog name.
   * @returns The value, or `NaN`.
   */
  selfNumber(name: string): number;
  /**
   * Walks the avatar towards a point on the ground (`MoveTo`).
   *
   * <b>A destination, not a velocity, and the server picks the speed.</b> That is what makes a speed hack impossible by
   * construction rather than by a check: the only number a client contributes is where it wants to go, which the server
   * clamps to the world and then approaches one tick of travel at a time.
   */
  moveTo(x: number, z: number): void;
  /**
   * Walks the avatar in a direction (`MoveDir`).
   *
   * @param heading Radians, measured from +X towards +Z — the same frame the server integrates in.
   * @param speedClass One of {@link SpeedClass}; anything else is refused and counted by the server.
   * @param changePhase
   *   How far into the server's tick this intent CHANGED, in 255ths — the share of the tick the server drains it in that
   *   still belongs to the velocity before it. 0 for a re-send of an unchanged intent, and for a client that cannot
   *   measure it.
   * @param boost The factor the class's speed is multiplied by, 1 to 4 (Shift+1..4); the server refuses more.
   * @param throttle The share of that to move at, in 255ths, 0 meaning all of it: the swoop's drive.
   *
   * <b>A CLASS, not a speed.</b> Same reason as {@link moveTo}: the client says "run", the server decides what running is.
   *
   * <b>The phase is what makes prediction and authority agree, rather than agree on average.</b> A tick advances a player
   * by one whole period of whatever intent it held at the boundary, while this client moves on the key event — so the two
   * integrate the same speed for different DURATIONS, and the stop positions differ by `v x (startPhase - stopPhase)`,
   * uniformly over a full tick of travel in either direction. With the phase the server splits the boundary tick between
   * the old velocity and the new one and the durations are equal. It is not a speed and cannot be used as one: the split
   * is a convex combination of two velocities the server itself granted.
   */
  moveDir(heading: number, speedClass: number, changePhase?: number, boost?: number, throttle?: number): void;
  /**
   * Names the entity the avatar is attacking, or 0 to clear (`SetTarget`).
   *
   * An ask, not a change: the server refuses a netId this session was never shown, and one whose entity is dead.
   */
  setTarget(netId: number): void;
  /**
   * Asks to be served over `radiusM` metres (`SetViewRadius`), or 0 for the profile's own.
   *
   * <b>An ask the server REFUSES rather than clamps</b> when it is outside the range `/typhon/demo.json` states, so a
   * caller that sends an unclamped slider value gets a session that was not widened and an `ACKS` reason. Growing it
   * sweeps the shell between the two radii and the client keeps everything it already holds — nothing resets.
   */
  setViewRadius(radiusM: number): void;
  /**
   * Asks to be flown to a city (`BoardShuttle`), naming it by its index in the client's own map data.
   *
   * <b>An ask the server refuses rather than approximates.</b> It checks that this session's avatar is standing at a
   * shuttleport and that the destination is a city other than the one it is standing in, and answers an `ACKS` reason
   * for either — `ShuttleNotAtPort` or `ShuttleBadDestination`. Nothing happens on the asking tick even when it is
   * accepted: the avatar queues, and the flight happens on the port's next landing, which is where a shuttle's
   * timetable becomes visible to whoever is waiting for it.
   */
  boardShuttle(destCity: number): void;
  /**
   * Gets on the swoop, or off it (`SetMount`). The server holds the state — it is what grants {@link SpeedClass.swoop} —
   * and replicates it as the avatar's `mounted` field; this only asks. Refused off a planet and while queued for a shuttle.
   */
  setMount(on: boolean): void;
  /** Puts the avatar in a combat stance (`SetStance`, the server's `Stances`: 0 none, 1 unarmed, 2 one-handed, 3 pistol). */
  setStance(stance: number): void;
  /**
   * Says something out loud (`Say`, SWG-09): heard by every session within 50 m of the avatar in its realm — this one
   * included, which is how the speaker's own line and bubble arrive, as the server's `Chat` rather than a local echo.
   *
   * @param text What to say, already clipped to the wire's 256 UTF-8 bytes (`clipUtf8`).
   * @returns Whether it was sent: `false` from a session that may not speak, and when the command's rate (one a second,
   *   a burst of two) is spent — in which case nothing was sent and the caller still holds the text.
   */
  say(text: string): boolean;
  /**
   * Takes a mission listed at the terminal the avatar stands at (`TakeMission`, missions.md § 3).
   *
   * <b>Accepted silently, refused out loud.</b> An accepted take sends no answer: the offer leaves the list and the body's
   * `journal` revision moves. A refusal — somebody took it first, three held already, too far from the terminal — comes
   * back as an `ACKS` reason through {@link TyphonSourceOptions.onMissionRefused}.
   *
   * @param offerNetId The offer, as this session holds it.
   * @param serial The offer's `serial`, which names it however its netId is reused.
   * @returns Whether it was sent.
   */
  takeMission(offerNetId: number, serial: number): boolean;
  /**
   * Cancels a mission this character holds (`AbandonMission`): it and its lair are destroyed.
   *
   * @param id The held mission's id, as the journal gave it.
   * @returns Whether it was sent.
   */
  abandonMission(id: string): boolean;
  /**
   * Gives another player some of this character's credits (`GiveCredits`, economy-foundation.md E0-7): `/tip` in chat.
   *
   * <b>Accepted silently, refused out loud</b>, as a take is: an accepted tip moves both wallets' `wallet` revisions, and a
   * refusal — not enough credits, too far, not a player — comes back through {@link TyphonSourceOptions.onTipRefused}.
   *
   * @param target The recipient's body, as this session holds it.
   * @param amount Credits, 1 to `MAX_TIP`.
   * @returns Whether it was sent.
   */
  giveCredits(target: number, amount: number): boolean;
  /**
   * Sends one of the bazaar's five commands (bazaar.md § 3.1): list, cancel, buy, collect, sell to the vendor.
   *
   * <b>Accepted silently, refused out loud</b> (B11): an accepted one moves the `items` and `wallet` revisions; a refusal comes
   * back through {@link TyphonSourceOptions.onMarketRefused} with the command it refused.
   *
   * @returns Whether it was sent: false from a session whose catalog has no such command, and when its rate is spent.
   */
  market(command: MarketCommand): boolean;
  /**
   * Asks for the god camera's view of the planet (`Overview`), or to come back to the player's own, keeping the avatar.
   *
   * <b>Idempotent, so it can be called every frame</b> with the state the UI wants: only a change is sent, and a new
   * session starts from the server's own state (off). The server refuses it off a planet and when `--max-spectators` is
   * full, and ends it when the avatar goes indoors; {@link TyphonSourceOptions.onOverviewRefused} says so.
   */
  setOverview(on: boolean): void;
  /** Whether the last {@link setOverview} the server has not refused asked for the god camera. */
  readonly overview: boolean;
  readonly stats: SourceStats;
  /** The simulated link's control, or null for a real connection. */
  readonly latency: LatencyControl | null;
}

export interface TyphonSourceOptions {
  /** The server refused a realm change, or the local rate limit did. Nothing else will ever say so. */
  readonly onRealmRefused?: () => void;
  /** The server refused a ride, or the local rate limit did. Nothing else will ever say so. */
  readonly onSpectateRefused?: () => void;

  /**
   * A boarding ask the server refused, or that the client's own bucket never sent.
   *
   * <b>The only thing that will ever say so.</b> An accepted boarding is visible in the avatar's `activity`, and the
   * flight itself in the body's position, so those two need no callback — but a refusal produces no frame of any kind,
   * and without this the browser would show an ask that stays in flight for the rest of the session.
   *
   * @param reason The `ACKS` reason, or `travel.REASON_NOT_SENT` when nothing left the client.
   */
  readonly onShuttleRefused?: (reason: number) => void;
  /**
   * A take or a cancel of a mission the server refused, with its `ACKS` reason (`data/missions.ts` names them) and, for a
   * cancel, the mission it named — `null` for a take.
   */
  readonly onMissionRefused?: (reason: number, cancelled: string | null) => void;
  /** A tip the server refused, with its `ACKS` reason (`data/wallet.ts` names them). */
  readonly onTipRefused?: (reason: number) => void;
  /** A bazaar command the server refused, with its `ACKS` reason (`data/market.ts` names them) and the command. */
  readonly onMarketRefused?: (reason: number, command: MarketCommand) => void;
  /** The server refused the god camera, or the local rate limit did. The session is still served the player's own view. */
  readonly onOverviewRefused?: () => void;
  /** The server's WebSocket URL, which must speak `typhon.3`. */
  readonly url: string;
  /** The clock render time comes from; the source feeds it every frame. */
  readonly clock: Clock;
  readonly events: EventSink;
  /**
   * Called when the session ends, with the close code and the server's reason.
   *
   * <b>The code is the only thing that tells a retry from a re-login</b>, and A3 added one that needs it: `4102` means the
   * token was not accepted, so presenting it again loops; `4103` means the account is already playing, so presenting it
   * again is exactly right once the other client has gone. The SDK has always reported both and this demo discarded them.
   */
  readonly onClosed?: (code: number, reason: string) => void;
  /** The application-declared session kind handed to the server's admission hook. Default `god`. */
  readonly kind?: string;
  readonly token?: string;
  /** The client's byte budget in the `ClientRegion` command. Default 256 KiB/s. */
  readonly budgetKiBps?: number;
  /** The viewpoint altitude in the region; default the camera's radius. */
  readonly altitudeM?: number;
  /** Record every inbound message, for an offline replay. */
  readonly record?: boolean;
}

/**
 * A live Typhon Subscriptions v2 connection as a {@link DataSource}: the SDK's `ReconnectingClient` drives the session,
 * its `FrameApplier` fills a store built from the server's own catalog, and the god camera's disc becomes the built-in
 * `ClientRegion` polygon.
 *
 * It owns its world and grid because only the catalog can size them: `WELCOME` arrives after the app is up, and a
 * reconnect to a server whose catalog moved rebuilds them. The renderer adopts {@link world} and {@link grid} once a
 * session is open — {@link stats}`.running` says when.
 */
export class TyphonSource implements DataSource {
  private readonly options: TyphonSourceOptions;
  private readonly client: ReconnectingClient;
  private readonly recorder: StreamRecorder | null;

  private applier: FrameApplier | null = null;
  private ping: PingScheduler | null = null;
  private commands: CommandQueue | null = null;
  private region: RegionSender | null = null;
  private attack: MessagePlan | null = null;
  private healed: MessagePlan | null = null;
  private hordeStatus: MessagePlan | null = null;
  private hordeRally: MessagePlan | null = null;
  private hordeRadar: MessagePlan | null = null;
  private chat: MessagePlan | null = null;
  private notice: MessagePlan | null = null;
  private mailNotice: MessagePlan | null = null;
  private whisper: MessagePlan | null = null;
  private tickControlCommand: MessagePlan | null = null;
  private viewRealmCommand: MessagePlan | null = null;
  private spectateCommand: MessagePlan | null = null;

  private moveToCommand: MessagePlan | null = null;

  private moveDirCommand: MessagePlan | null = null;

  private setTargetCommand: MessagePlan | null = null;

  private setViewRadiusCommand: MessagePlan | null = null;

  private boardShuttleCommand: MessagePlan | null = null;
  private setMountCommand: MessagePlan | null = null;
  private setStanceCommand: MessagePlan | null = null;
  private sayCommand: MessagePlan | null = null;
  private takeMissionCommand: MessagePlan | null = null;
  private abandonMissionCommand: MessagePlan | null = null;
  private giveCreditsCommand: MessagePlan | null = null;
  private overviewCommand: MessagePlan | null = null;
  /** The bazaar's commands by catalog name (`MarketList` …), those the catalog holds. */
  private marketCommands = new Map<string, MessagePlan>();

  /** The takes and cancels sent and not refused yet, by seq: the mission a cancel named, `null` for a take. */
  private readonly pendingMissionSeqs = new PendingSeqs<string | null>(MISSION_ANSWER_MS);
  /** The tips sent and not refused yet, by seq, with their amount. */
  private readonly pendingTipSeqs = new PendingSeqs<number>(TIP_ANSWER_MS);
  /** The bazaar commands sent and not refused yet, by seq. */
  private readonly pendingMarketSeqs = new PendingSeqs<MarketCommand>(MARKET_ANSWER_MS);

  /** The sphere radius last asked for, metres; 0 for none asked. See {@link effectiveRadiusM}. */
  private askedViewRadiusM = 0;
  /** The sequence of the `Spectate` still awaiting an answer, or -1. */
  private pendingSpectateSeq = -1;
  /** The netId this client last asked to ride; see {@link DataSource.spectatingNetId}. */
  private spectating = 0;
  /** The sequence of the `ViewRealm` still awaiting an answer, or -1. See {@link viewRealm}. */
  private pendingRealmSeq = -1;
  /** The realm the last `REALM` block put this session in, derived once per change rather than per frame. */
  private currentRealm: RealmView | null = null;
  /** How many `RESET` frames have been applied; see {@link DataSource.resetCount}. */
  private resets = 0;
  private pendingRegion: { x: number; z: number; radius: number } | null = null;
  private lastSentRegion: { x: number; z: number; radius: number } | null = null;
  /** The `DEBUG` block's two payloads, decoded in place: one object each for the session's life, not one per frame. */
  private readonly debugGrid = new DebugGrid();
  private readonly debugGeometry = new PushGeometry();
  private readonly debugReader = new WireReader();
  private readonly debugView: MutableDebugView = { grid: null, geometry: null };
  private debugGridSeen = false;
  private debugGeometrySeen = false;
  /** The served radius derived from the newest geometry, and the version it came from. */
  private servedRadiusM = 0;
  private servedRadiusVersion = -1;
  private ticks = 0;
  private lastTick = 0;
  private viewComplete = false;
  private applyMs = 0;
  /** Arrival times and byte counts of the last second's messages. */
  private readonly byteTimes: number[] = [];
  private readonly byteCounts: number[] = [];

  constructor(options: TyphonSourceOptions) {
    this.options = options;
    this.recorder = options.record === true ? new StreamRecorder() : null;
    this.client = new ReconnectingClient({
      url: options.url,
      kind: options.kind ?? 'god',
      token: options.token ?? '',
      // DEBUG carries the replication grid and this session's delivered cells (CLI3D-03). The server grants it only under
      // SessionLimits.AllowDebug — the demo's god kind has it, a player's does not — and a refusal is not an error: the
      // SDK checks the granted set against what was asked and the overlay simply has nothing to draw.
      caps: Capabilities.Stats | Capabilities.Debug,
      handlers: {
        onWelcome: (session, connection) => {
          this.onWelcome(session, connection);
        },
        onTick: (message, recvMs) => {
          this.onTick(message, recvMs);
        },
        onPong: (pong, recvMs) => {
          this.ping?.onPong(pong, recvMs);
        },
        onMessage: (message, recvMs) => {
          this.recorder?.record(message, recvMs);
        },
        onClose: (close) => {
          this.onClose();

          // Not reported when this client asked for the close. The SDK's reconnect hands `onClose` up before it checks its own
          // `running` flag, so `dispose()` — which is what logging out and unmounting the viewport both do — arrived here as an
          // ordinary close with code 1000. The store then recorded "the server closed the session (1000)" AFTER `logOut` had
          // cleared it, and the login screen showed a clean logout as a refusal.
          if (!this.disposed) {
            this.options.onClosed?.(close.code, close.reason);
          }
        },
      },
    });
  }

  /** The store the session fills, or `null` before the first `WELCOME`. */
  get world(): WorldStore | null {
    return this.applier?.world ?? null;
  }

  /** The far tier's per-cell counts, or `null`. */
  get grid(): AggregateGrid | null {
    return this.applier?.grids[0] ?? null;
  }

  /** What the server has said about this session's replication; both halves stay `null` until the first one arrives. */
  /**
   * The server's account of this session's replication.
   *
   * One retained object, rewritten in place — which is what {@link DebugView}'s own contract says and what this getter did
   * not do. It is read once a frame in the live path, so a fresh literal here was 60 objects a second, invisible against
   * the mock (whose `debug` is `null`) and real against a server.
   */
  get debug(): DebugView {
    this.debugView.grid = this.debugGridSeen ? this.debugGrid : null;
    this.debugView.geometry = this.debugGeometrySeen ? this.debugGeometry : null;
    return this.debugView;
  }

  get clock(): Clock {
    return this.options.clock;
  }

  /** The session's recording, when `record` was asked for: replay it with the SDK's `replayStream`. */
  get recording(): StreamRecorder | null {
    return this.recorder;
  }

  /** The round trip the `PING` loop measures, in milliseconds. */
  get rttMs(): number {
    return this.ping?.rttMs ?? 0;
  }

  /**
   * The near tier's radius the session is **actually served**, in metres, or 0 before it is known.
   *
   * **This reads the server's own geometry first** (CLI3D-06, possible only since CLI3D-03 put `PUSH_GEOMETRY` on the
   * client): a sphere reports R′ as the session holds it, and a region reports the in-radius of the hull the server
   * kept. Both are what the engine is serving *after* any clamp. Falling back to the requested radius is a last resort
   * for a session with no `DEBUG` cap, and it is the number that was previously shown always — so the ground's
   * near-radius ring and the heatmap fade were drawn at the radius the camera **asked for**, which is exactly the
   * quantity #1075 says the server silently shrinks.
   *
   * <b>The fallback asks the SPHERE first.</b> A player session has no region, so `sendRegion` sends nothing for it —
   * but the caller still offers one, and a pending region's radius was therefore the fallback for a session that has a
   * sphere: the HUD read "1500 m" (the god camera's default) beside a panel that said the session was served 192.
   * `SetViewRadius` is what a sphere session asked for, and it is the right last resort for one.
   */
  get effectiveRadiusM(): number {
    const g = this.debugGeometrySeen ? this.debugGeometry : null;
    if (g !== null) {
      // Recomputed only when the server sent a new geometry: this is read once per frame by the renderer, and the hull
      // walk is a square root per edge.
      if (g.version !== this.servedRadiusVersion) {
        this.servedRadiusVersion = g.version;
        this.servedRadiusM = g.shape === PushShape.Sphere ? g.radiusM : hullInRadiusM(g);
      }

      if (this.servedRadiusM > 0) {
        return this.servedRadiusM;
      }
    }

    return this.askedViewRadiusM > 0
      ? this.askedViewRadiusM
      : (this.lastSentRegion?.radius ?? this.pendingRegion?.radius ?? 0);
  }

  get stats(): SourceStats {
    return {
      name: `typhon ${this.options.url}`,
      running: this.applier !== null,
      ticksApplied: this.ticks,
      lastTick: this.lastTick,
      viewComplete: this.viewComplete,
      wireBytesPerSec: this.wireBytesPerSec(),
      applyMs: this.applyMs,
      server: this.serverStats(),
      session: this.sessionCost(),
    };
  }

  /** A real link has no simulated latency to control. */
  get latency(): LatencyControl | null {
    return null;
  }

  /** Whether {@link dispose} has been called, so a close this client asked for is not reported as the server's. */
  private disposed = false;

  start(): void {
    this.client.start();
  }

  dispose(): void {
    // Set BEFORE stop(), because stop() synchronously drives the close callback above.
    this.disposed = true;
    this.ping?.stop();
    this.client.stop();

    // Cleared, because stats.running is derived from it: a disposed source reported itself as running for the rest of the page's life.
    this.applier = null;
  }

  /** The god camera's disc, sent as the smallest quad that contains it (W28: a quad is the minimum footprint). */
  setRegion(x: number, z: number, radius: number): void {
    this.pendingRegion = { x, z, radius };
    this.sendRegion();
  }

  /**
   * Holds or resumes the SERVER's world, for every session (`TickControl` in `TatooineReplication.cs`, handled off the tick). The region keeps being
   * sent: the server keeps the newest one for the next tick that runs, so a step after the camera moved shows where it looks now.
   */
  setPaused(paused: boolean): void {
    this.sendTickControl(paused ? TICK_CONTROL_PAUSE : TICK_CONTROL_RESUME, 0, 1);
  }

  /** @inheritdoc */
  step(ticks: number): void {
    this.sendTickControl(TICK_CONTROL_STEP, Math.max(1, Math.round(ticks)), 1);
  }

  /** @inheritdoc */
  setTimeScale(scale: number): void {
    this.sendTickControl(TICK_CONTROL_SCALE, 0, scale);
  }

  private sendTickControl(action: number, ticks: number, scale: number): void {
    if (this.tickControlCommand === null || !this.canPause) {
      return;
    }

    this.commands?.enqueue(this.tickControlCommand, { action, ticks, scale });
    this.sendPending();
  }

  /** @inheritdoc */
  get worldPaused(): boolean {
    return this.options.clock.isPaused;
  }

  /** @inheritdoc */
  get worldTimeScale(): number {
    return this.options.clock.timeScale;
  }

  /** Whether this session may ask to look at another realm: the catalog declares the command and the role may send it. */
  get canViewRealm(): boolean {
    return this.viewRealmCommand !== null;
  }

  /**
   * Asks to be put in another realm.
   *
   * Rate-limited by the catalog at one per tick with a burst of two, because every accepted ask costs a whole-realm
   * RESET — the dearest frame there is. A refused one is answered in `ACKS` rather than dropped, so a client that is
   * waiting on the switch learns that it is not coming.
   */
  viewRealm(realmId: number): void {
    if (this.viewRealmCommand === null) {
      return;
    }

    // The sequence is KEPT, so the refusal the server sends can be matched to the ask that caused it. Without this the
    // `ACKS` block — which the server was deliberately given reason codes to fill — reaches nothing, and a viewer whose
    // crossing was refused waits out the fade's whole safety limit behind an opaque screen for an answer that had
    // already arrived.
    const seq = this.commands?.enqueue(this.viewRealmCommand, { realm: realmId }) ?? CommandRefused.RateLimited;
    this.pendingRealmSeq = seq >= 0 ? seq : -1;
    if (seq >= 0) {
      // Asking for a realm ENDS a ride, server-side: an anchored session cannot be placed, so the server stops the ride
      // and puts the session where it asked instead. Mirrored here so the HUD stops naming a subject the moment the
      // viewer has said they want to be somewhere else, rather than a frame later when SELF reports it.
      this.spectating = 0;
    }
    if (seq < 0) {
      // The local bucket was empty, so nothing was sent and no ack will ever come for it. Refused here, immediately,
      // rather than by a timeout later.
      this.options.onRealmRefused?.();
    }
  }

  /** Whether this session may ask to ride an entity: the catalog declares the command. */
  get canSpectate(): boolean {
    return this.spectateCommand !== null;
  }

  /** Whether this session may play: the catalog declares the movement intents (A9). */
  get canPlay(): boolean {
    return this.moveToCommand !== null && this.moveDirCommand !== null;
  }

  /** @inheritdoc */
  moveTo(x: number, z: number): void {
    if (this.moveToCommand === null || this.worldPaused) {
      return;
    }

    // No sequence kept, unlike ViewRealm and Spectate. Those two are asks whose refusal the client must notice, because
    // each changes the session's whole view; a dropped step is answered by the next one 16 ms later, and a client that
    // reacted to one would flicker on every rate limit.
    this.commands?.enqueue(this.moveToCommand, { x, z });
    this.sendPending();
  }

  /** @inheritdoc */
  moveDir(heading: number, speedClass: number, changePhase = 0, boost = 1, throttle = 0): void {
    if (this.moveDirCommand === null || this.worldPaused) {
      return;
    }

    this.commands?.enqueue(this.moveDirCommand, { heading, speedClass, changePhase, boost, throttle });
    this.sendPending();
  }

  /**
   * Sends whatever is queued, now.
   *
   * @remarks
   * <b>Called on every enqueue of a movement verb, and not only from `onTick`, which is where the whole batch used to be
   * sent.</b> Flushing only when a server frame ARRIVES means an intent produced just after one waits most of a tick
   * period before it is even put on the wire — latency the client adds to itself, on top of the round trip and the
   * interpolation delay, and paid twice per press because the stop waits the same way. The press is the event; the send
   * belongs to it.
   *
   * Cheap to call repeatedly: `CommandQueue.flush` writes nothing when the queue is empty, and the movement verbs are
   * already suppressed to a change plus a periodic refresh by `player-intent`. Does nothing before the first frame, when
   * there is no applied tick to stamp a batch with.
   */
  private sendPending(): void {
    const applier = this.applier;
    const connection = this.client.connection;
    if (applier === null || connection === null) {
      return;
    }

    // NOTHING may be sent before the first applied frame, and this guard is the whole reason the old code was safe: the
    // flush used to live in `onTick`, which by definition runs after `WELCOME`. Sending on the enqueue instead reaches a
    // socket that is open but has not finished its handshake, and the server closes the session with
    // "message type 0x4 before WELCOME" — which cost a whole debugging round, because the symptom is a session that
    // silently receives nothing rather than an error at the call site.
    if (this.ticks === 0) {
      return;
    }

    // Realm-framed fields (a region's vertices) travel over the session's realm frame (typhon.3).
    this.commands?.flush(
      applier.tick,
      (bytes) => {
        connection.send(bytes);
      },
      applier.realmFrame,
    );
  }

  /** @inheritdoc */
  setTarget(netId: number): void {
    if (this.setTargetCommand === null || this.worldPaused) {
      return;
    }

    this.commands?.enqueue(this.setTargetCommand, { netId });
    this.sendPending();
  }

  setViewRadius(radiusM: number): void {
    // Absent from the catalog on a server that does not declare it, which is a server whose sessions have a fixed
    // radius: the panel reads the same catalog and offers no slider, so this is the belt to that braces.
    if (this.setViewRadiusCommand === null) {
      return;
    }

    const asked = Math.max(0, Math.round(radiusM));
    this.commands?.enqueue(this.setViewRadiusCommand, { radiusM: asked });
    this.askedViewRadiusM = asked;
    this.sendPending();
  }

  boardShuttle(destCity: number): void {
    // Absent from the catalog on a server that declares no shuttles, exactly as the radius command is on one whose
    // sessions have a fixed radius. The prompt reads the same catalog and offers nothing, so this is the belt to that
    // braces.
    if (this.boardShuttleCommand === null) {
      return;
    }

    if (this.worldPaused) {
      this.options.onShuttleRefused?.(REASON_NOT_SENT);
      return;
    }

    const seq =
      this.commands?.enqueue(this.boardShuttleCommand, { destCity: Math.max(0, Math.round(destCity)) }) ??
      CommandRefused.RateLimited;
    if (seq < 0) {
      // Nothing was sent, so no ack will ever come for it. Reported immediately rather than left to the panel's
      // timeout: the client knows this one for certain, and two clicks in one tick is enough to cause it.
      this.pendingBoardSeq = -1;
      this.options.onShuttleRefused?.(REASON_NOT_SENT);
      return;
    }

    this.pendingBoardSeq = seq;
    this.sendPending();
  }

  /** The sequence of the boarding ask awaiting an answer, or -1; see {@link SourceOptions.onShuttleRefused}. */
  private pendingBoardSeq = -1;

  setMount(on: boolean): void {
    if (this.setMountCommand === null || this.worldPaused) {
      return;
    }

    this.commands?.enqueue(this.setMountCommand, { on: on ? 1 : 0 });
    this.sendPending();
  }

  setStance(stance: number): void {
    if (this.setStanceCommand === null || this.worldPaused) {
      return;
    }

    this.commands?.enqueue(this.setStanceCommand, { stance });
    this.sendPending();
  }

  takeMission(offerNetId: number, serial: number): boolean {
    return this.sendMission(this.takeMissionCommand, { offer: offerNetId, serial }, null);
  }

  abandonMission(id: string): boolean {
    // A 64-bit entity id: the journal carries it as decimal text, and only a bigint holds it exactly.
    let mission: bigint;
    try {
      mission = BigInt(id);
    } catch {
      return false;
    }

    return this.sendMission(this.abandonMissionCommand, { mission }, id);
  }

  giveCredits(target: number, amount: number): boolean {
    if (this.giveCreditsCommand === null || this.ticks === 0 || target === 0 || amount < 1 || this.worldPaused) {
      return false;
    }

    const seq = this.commands?.enqueue(this.giveCreditsCommand, { target, amount }) ?? CommandRefused.RateLimited;
    if (seq < 0) {
      return false;
    }

    this.pendingTipSeqs.add(seq, amount, performance.now());
    this.sendPending();
    return true;
  }

  market(command: MarketCommand): boolean {
    const wire = marketWire(command);
    const plan = wire === null ? undefined : this.marketCommands.get(wire.name);
    if (wire === null || plan === undefined || this.ticks === 0 || this.worldPaused) {
      return false;
    }

    let seq: number;
    try {
      seq = this.commands?.enqueue(plan, wire.values) ?? CommandRefused.RateLimited;
    } catch {
      // A field this catalog's command does not declare: a server older or newer than this client. Nothing was sent.
      return false;
    }

    if (seq < 0) {
      return false;
    }

    this.pendingMarketSeqs.add(seq, command, performance.now());
    this.sendPending();
    return true;
  }

  private sendMission(command: MessagePlan | null, values: FieldValues, cancelled: string | null): boolean {
    if (command === null || this.ticks === 0 || this.worldPaused) {
      return false;
    }

    const seq = this.commands?.enqueue(command, values) ?? CommandRefused.RateLimited;
    if (seq < 0) {
      return false;
    }

    this.pendingMissionSeqs.add(seq, cancelled, performance.now());
    this.sendPending();
    return true;
  }

  say(text: string): boolean {
    if (this.sayCommand === null || text.length === 0 || this.ticks === 0) {
      return false;
    }

    const seq = this.commands?.enqueue(this.sayCommand, { text }) ?? CommandRefused.RateLimited;
    if (seq < 0) {
      return false;
    }

    this.sendPending();
    return true;
  }

  setOverview(on: boolean): void {
    // Absent from a god session's catalog view, whose camera already sees the planet.
    if (this.overviewCommand === null || on === this.overviewAsked || this.ticks === 0) {
      return;
    }

    const seq = this.commands?.enqueue(this.overviewCommand, { on: on ? 1 : 0 }) ?? CommandRefused.RateLimited;
    if (seq < 0) {
      // Nothing was sent, so no ack will come. The belief stays what the server has.
      this.options.onOverviewRefused?.();
      return;
    }

    this.overviewAsked = on;
    this.pendingOverviewSeq = on ? seq : -1;
    this.sendPending();
  }

  /** What this client last asked the server for; the server's state on a new session is off. */
  private overviewAsked = false;

  /** The sequence of the god-camera ask awaiting an answer, or -1. Only an ask to switch on can be refused. */
  private pendingOverviewSeq = -1;

  /** Whether this session's last accepted ask put it in the god camera. Read by the app to send regions while it is. */
  get overview(): boolean {
    return this.overviewAsked;
  }

  /** The netId this client last asked to ride; see {@link DataSource.spectatingNetId}. */
  get spectatingNetId(): number {
    return this.spectating;
  }

  /**
   * Asks to ride an entity, or to stop.
   *
   * Rate-limited at one per tick with a burst of two, as `ViewRealm` is and for the same reason: every accepted ask
   * changes the session's profile, and a profile change is a whole `RESET`.
   */
  spectate(netId: number): void {
    if (this.spectateCommand === null) {
      return;
    }

    const seq = this.commands?.enqueue(this.spectateCommand, { netId }) ?? CommandRefused.RateLimited;
    this.pendingSpectateSeq = seq >= 0 ? seq : -1;
    if (seq < 0) {
      // Nothing was sent, so no ack will ever come for it. The belief is not updated: the client is still riding
      // whatever it was riding, which is the truth.
      this.options.onSpectateRefused?.();
      return;
    }

    this.spectating = netId;
  }

  /** The controlled entity's netId, from `SELF`; see {@link DataSource.selfNetId}. */
  get selfNetId(): number {
    return this.applier?.selfState.netId ?? 0;
  }

  /** An owner-only field of the controlled entity; see {@link DataSource.selfNumber}. */
  selfNumber(name: string): number {
    return this.applier?.selfState.number(name) ?? NaN;
  }

  /** The realm this session is in, or `null` before its first `REALM` block and after a `REALM(NONE)`. */
  get realm(): RealmView | null {
    return this.currentRealm;
  }

  /** How many `RESET` frames have been applied; see {@link DataSource.resetCount}. */
  get resetCount(): number {
    return this.resets;
  }

  /** @inheritdoc */
  get canPause(): boolean {
    return this.tickControlCommand !== null && PAGE_ON_SERVER_BOX;
  }

  /** @inheritdoc */
  get canStep(): boolean {
    return this.canPause;
  }

  private onWelcome(session: SessionInfo, connection: Connection): void {
    const plan = session.plan;
    // A new session, resumed or not, opens on the player's own profile: the app asks for the god camera again if it is
    // still in it.
    this.overviewAsked = false;
    this.pendingOverviewSeq = -1;
    this.applier = new FrameApplier(plan, {
      clock: this.options.clock,
      onEvent: (event) => {
        this.onEvent(event);
      },
      // Counted rather than acted on, for the same reason as the realm below: this runs inside `applier.apply()`, and
      // dropping the app's selection there would do it in the middle of a decode. The app compares the count at the
      // top of its frame.
      onReset: () => {
        this.resets++;
      },
      // The server drops the region it held on a realm change: the sender forgets it and the camera's goes out again.
      //
      // Deriving the view here rather than in the app is deliberate, and it is the only work this callback may do.
      // It runs INSIDE `applier.apply()`, on the tick path: the app reads `realm` at the top of its frame instead,
      // so a scene swap costs the frame that notices it rather than the decode that caused it.
      onRealmChanged: (_previous, current) => {
        this.currentRealm = realmViewOf(current);
        this.pendingRealmSeq = -1;
        this.region?.realmChanged();

        // The PENDING region is dropped, not re-sent. It holds the camera's position in the realm being LEFT, and the
        // camera does not move until `resetForRealm` runs at the top of the next frame — so re-sending it here encodes
        // planet coordinates in the new realm's frame. `encodeQuant` clamps rather than throws, so a planet-sized quad
        // collapses every corner onto one corner of a 64 m interior: a degenerate hull the server then refuses. The
        // camera sends its own the moment it has moved.
        this.pendingRegion = null;
        this.lastSentRegion = null;
      },
      onDebug: (subType, data, offset, length) => {
        this.onDebug(subType, data, offset, length);
      },
    });
    // ── The server's real tick period, before a single frame is interpolated ────────────────────────────────────────
    //
    // The clock is constructed from a COMPILED-IN period, because it exists before any connection. It then learns the real
    // one only from a `PERIOD` field, which the server sends when the period CHANGES — so a server that simply runs at a
    // different rate than this client assumed never corrects it, and the clock maps every tick to the wrong instant for
    // the whole session. At `--hz 25` against an assumed 10 Hz that is a timeline running 2.5x too slow: render time
    // falls behind, snaps forward, and entities move in jumps rather than lines. It is not a dropped-message problem,
    // which is what it looks like.
    //
    // The catalog carries it, and the catalog is in hand here, before the first frame. Seeded through the same entry
    // point a later change would use: with no pieces recorded yet it simply becomes the base period.
    const periodMs = plan.catalog.tick.periodUs / 1000;
    if (periodMs > 0) {
      this.options.clock.onPeriodChange(0, periodMs);
    }

    this.attack = plan.eventByName('Attack');
    this.healed = plan.eventByName('Healed');
    this.chat = plan.eventByName('Chat');
    this.notice = plan.eventByName('PlayerNotice');
    this.mailNotice = plan.eventByName('MailNotice');
    this.whisper = plan.eventByName('Whisper');
    this.hordeStatus = plan.eventByName('HordeStatus');
    this.hordeRally = plan.eventByName('HordeRally');
    this.hordeRadar = plan.eventByName('HordeRadar');

    // The server's clock, for an operator (TickControl). Absent from a catalog that does not declare it, and refused by the server for a session
    // that is not an operator; canPause offers it only where the server grants it.
    this.tickControlCommand = plan.commandByName('TickControl');
    this.viewRealmCommand = plan.commandByName('ViewRealm');
    this.spectateCommand = plan.commandByName('Spectate');

    // A9's three. Absent from a god session's catalog view the same way Spectate is absent from a player's: the engine
    // compiles what a role may send, so `canPlay` below is the engine's answer rather than the client's guess.
    this.moveToCommand = plan.commandByName('MoveTo');
    this.moveDirCommand = plan.commandByName('MoveDir');
    this.setTargetCommand = plan.commandByName('SetTarget');
    this.setViewRadiusCommand = plan.commandByName('SetViewRadius');
    this.boardShuttleCommand = plan.commandByName('BoardShuttle');
    this.setMountCommand = plan.commandByName('SetMount');
    this.setStanceCommand = plan.commandByName('SetStance');
    this.sayCommand = plan.commandByName('Say');
    this.takeMissionCommand = plan.commandByName('TakeMission');
    this.abandonMissionCommand = plan.commandByName('AbandonMission');
    this.giveCreditsCommand = plan.commandByName('GiveCredits');
    this.overviewCommand = plan.commandByName('Overview');
    this.marketCommands = new Map();
    for (const name of MARKET_COMMAND_NAMES) {
      const command = plan.commandByName(name);
      if (command !== null) {
        this.marketCommands.set(name, command);
      }
    }

    this.commands = new CommandQueue({ plan });
    this.region =
      plan.clientRegion === null
        ? null
        : new RegionSender({
            plan,
            send: (type, values) => this.commands?.enqueue(type, values),
            // The session's realm (typhon.3): a region is a polygon in a flat realm, a polyhedron in a deep one.
            realm: () => this.applier?.realmFrame ?? null,
            onRejected: () => {
              // The server kept the previous region, so the NEXT identical request is the one not worth sending — which is a fact about what was last
              // sent, not a reason to forget where the camera is. Clearing pendingRegion also zeroed the reported effective radius and made the
              // altitude default unreachable for the rest of the session, because sendRegion bails when there is nothing pending.
              this.lastSentRegion = this.pendingRegion;
            },
          });
    this.ping = new PingScheduler({
      pingHz: plan.catalog.tick.pingHz,
      send: (message) => {
        connection.sendPing(message);
      },
      lastAppliedTick: () => this.lastTick,
    });
    this.ping.start();
    this.sendRegion();
  }

  /**
   * A `DEBUG` sub-block. Unknown ones are ignored on purpose: the block is defined to be skippable, and `CLUSTER_AABBS`
   * and `MIGRATIONS` are reserved for sub-types this client does not draw yet.
   *
   * A malformed payload is swallowed with a note rather than closing the session. `DEBUG` is an *overlay*: the rest of
   * the frame has already been applied and is correct, and `PUSH_GEOMETRY` is explicitly experimental — its layout may
   * change without a protocol version, so a server one step ahead of this client must cost the overlay, not the view.
   */
  private onDebug(subType: number, data: Uint8Array, offset: number, length: number): void {
    const r = this.debugReader.reset(data.subarray(offset, offset + length));
    try {
      if (subType === DebugSubType.Grid) {
        this.debugGrid.readFrom(r);
        this.debugGridSeen = true;
      } else if (subType === DebugSubType.PushGeometry) {
        this.debugGeometry.readFrom(r);
        this.debugGeometrySeen = true;
      }
    } catch (error) {
      console.warn(
        `typhon: a DEBUG sub-block 0x${subType.toString(16)} did not decode; the overlay keeps the last one`,
        error,
      );
    } finally {
      r.release();
    }
  }

  private onClose(): void {
    this.ping?.stop();
    this.ping = null;
    this.commands?.clear();

    // Every belief about an outstanding ASK dies with the session that made it, and both halves matter. The ride:
    // a resumed session is re-anchored by the server or it is not, and `SELF` says which — keeping the belief instead
    // would leave the region suppressed for a god camera that is no longer riding anything, so it would be served
    // nothing at all and never ask again. The sequences: a new `CommandQueue` starts again at 1, so a kept
    // `pendingSpectateSeq` of 3 matches an unrelated post-reconnect command and rolls a live ride back on its ack.
    this.spectating = 0;
    this.pendingSpectateSeq = -1;
    this.pendingRealmSeq = -1;
    this.pendingMissionSeqs.clear();
    this.pendingTipSeqs.clear();
    this.pendingMarketSeqs.clear();
    // The store stays: a resume refills it with a RESET frame, and the renderer keeps drawing meanwhile.
    // So does the realm, for the same reason and more strongly — a resumed session's first frame is a
    // `RESET|REALM` of the realm its token recorded (12-realms § 1.6), so clearing it here would tear the scene
    // down and build the same one back for the length of a reconnect.
  }

  private onTick(message: Uint8Array, recvMs: number): void {
    const applier = this.applier;
    if (applier === null) {
      return;
    }

    const started = performance.now();
    applier.apply(message, recvMs);
    this.applyMs = performance.now() - started;
    this.ticks++;
    this.lastTick = applier.tick;
    this.viewComplete = (applier.flags & TickFlags.ViewComplete) !== 0;
    this.byteTimes.push(recvMs);
    this.byteCounts.push(message.length);
    while (this.byteTimes.length > 0 && recvMs - this.byteTimes[0] > 1000) {
      this.byteTimes.shift();
      this.byteCounts.shift();
    }

    // Command outcomes arrive in the frame that carries their effects (§ 8): a refused region is one of them.
    const region = this.region;
    for (let i = 0; i < applier.acks.count; i++) {
      const seq = applier.acks.seq[i];
      region?.onAck(seq, applier.acks.reason[i]);

      // A refused realm change. The realm itself never arrives, so this is the only thing that will ever tell the app
      // the crossing is not coming — everything else waits for a frame that was never going to be sent.
      if (seq === this.pendingRealmSeq) {
        this.pendingRealmSeq = -1;
        this.options.onRealmRefused?.();
      }

      // A refused ride. The belief has to be rolled back here or the HUD keeps naming a subject the server declined,
      // and the client's own release would then be a no-op against a server that never started.
      if (seq === this.pendingSpectateSeq) {
        this.pendingSpectateSeq = -1;
        this.spectating = 0;
        this.options.onSpectateRefused?.();
      }

      // A refused boarding. An ACCEPTED one is never acked, so this branch only ever carries bad news — which is why
      // the panel reads acceptance from the avatar's activity instead of from here.
      if (seq === this.pendingBoardSeq) {
        this.pendingBoardSeq = -1;
        this.options.onShuttleRefused?.(applier.acks.reason[i]);
      }

      // A refused take or cancel: the only thing that will say so, since an accepted one is not answered at all.
      const nowMs = performance.now();
      const cancelled = this.pendingMissionSeqs.take(seq, nowMs);
      if (cancelled !== undefined) {
        this.options.onMissionRefused?.(applier.acks.reason[i], cancelled);
      }

      // A refused tip, likewise: an accepted one moves the wallets and is not answered.
      if (this.pendingTipSeqs.take(seq, nowMs) !== undefined) {
        this.options.onTipRefused?.(applier.acks.reason[i]);
      }

      // A refused bazaar command, likewise (B11): the panel shows the reason on the row it was about.
      const market = this.pendingMarketSeqs.take(seq, nowMs);
      if (market !== undefined) {
        this.options.onMarketRefused?.(applier.acks.reason[i], market);
      }

      // A refused god camera: the session is still served the player's own view, so the belief goes back to off.
      if (seq === this.pendingOverviewSeq) {
        this.pendingOverviewSeq = -1;
        this.overviewAsked = false;
        this.options.onOverviewRefused?.();
      }
    }

    // One batch a frame, sharing its client tick — the newest applied server tick (§ 10).
    region?.poll();
    this.sendPending();
  }

  private onEvent(event: EventRecord): void {
    if (this.chat !== null && event.type === this.chat) {
      this.options.events.onChat(event.tick, event.number('speaker'), event.text('text'));
      return;
    }

    if (this.notice !== null && event.type === this.notice) {
      const other = event.text('other');
      this.options.events.onNotice?.({
        tick: event.tick,
        items: event.number('ledger') === 2,
        incoming: event.number('incoming') !== 0,
        template: event.number('template'),
        mk: event.number('mk'),
        count: event.number('count'),
        amount: Number(event.integer64('amount') ?? 0n),
        ref: String(event.integer64('ref') ?? 0n),
        kind: event.text('kind'),
        other: other === '' ? null : other,
        name: event.text('name'),
      });
      return;
    }

    if (this.mailNotice !== null && event.type === this.mailNotice) {
      this.options.events.onMail?.({
        mail: String(event.integer64('mail') ?? 0n),
        kind: event.number('kind'),
        unread: event.number('unread'),
        from: event.text('from'),
        subject: event.text('subject'),
      });
      return;
    }

    if (this.whisper !== null && event.type === this.whisper) {
      this.options.events.onWhisper?.(event.text('other'), event.text('text'), event.number('outgoing') !== 0);
      return;
    }

    if (this.hordeStatus !== null && event.type === this.hordeStatus) {
      this.options.events.onHorde?.({
        event: String(event.integer64('event') ?? 0n),
        phase: phaseOf(event.number('phase')),
        city: event.number('city'),
        help: event.number('help'),
        startsInS: event.number('startsIn'),
        heardAtMs: performance.now(),
        raiders: event.number('raiders'),
        committed: event.number('committed'),
        present: event.number('present'),
        x: event.number('x'),
        z: event.number('z'),
        fortX: event.number('fx'),
        fortZ: event.number('fz'),
        hallX: event.number('hx'),
        hallZ: event.number('hz'),
        hallHp: event.number('hall'),
        fortHp: event.number('fort'),
      });
      return;
    }

    if (this.hordeRadar !== null && event.type === this.hordeRadar) {
      const count = Math.min(8, event.number('count'));
      const blips: { x: number; z: number; n: number }[] = [];
      for (let i = 0; i < count; i++) {
        blips.push({
          x: event.number(`x${String(i)}`),
          z: event.number(`z${String(i)}`),
          n: event.number(`n${String(i)}`),
        });
      }

      this.options.events.onRadar?.({ event: String(event.integer64('event') ?? 0n), blips });
      return;
    }

    if (this.hordeRally !== null && event.type === this.hordeRally) {
      this.options.events.onRally?.({
        event: String(event.integer64('event') ?? 0n),
        x: event.number('x'),
        z: event.number('z'),
        state: event.number('state'),
      });
      return;
    }

    if (this.healed !== null && event.type === this.healed) {
      this.options.events.onHeal?.(event.tick, event.number('body'), event.number('amount'));
      return;
    }

    if (this.attack === null || event.type !== this.attack) {
      return;
    }

    const target = event.number('target');
    // Both ends, and either may be 0: the engine names an entity by the netId the SESSION holds, so an end this session
    // was never shown travels as 0. The sink's contract already says so, and the renderer needs two ends for a line.
    this.options.events.onAttack(
      event.tick,
      event.number('attacker'),
      target,
      event.number('amount'),
      this.healthOf(target),
      event.number('crit') !== 0,
    );
  }

  /** The target's health after the hit: events apply after this frame's updates, so the store already holds it. */
  private healthOf(netId: number): number {
    const world = this.applier?.world;
    if (world === undefined) {
      return 0;
    }

    const location = world.locate(netId);
    if (location === NOT_FOUND) {
      return 0;
    }

    const store = world.archetypeStore(archetypeOf(location));
    const field = store.fieldIndex('hp');
    return field < 0 ? 0 : store.fieldAt(field)[slotOf(location)];
  }

  private sendRegion(): void {
    const pending = this.pendingRegion;
    if (pending === null || this.region === null) {
      return;
    }

    const { x, z, radius } = pending;
    const quad = [x - radius, z - radius, x + radius, z - radius, x + radius, z + radius, x - radius, z + radius];
    // A deep realm takes a polyhedron: the quad as a box, radius deep on each side of the ground plane.
    const vertices =
      this.region.dims === 3
        ? [-radius, radius].flatMap((y) => [0, 2, 4, 6].flatMap((i) => [quad[i], quad[i + 1], y]))
        : quad;
    this.region.setRegion(vertices, this.options.altitudeM ?? radius, this.options.budgetKiBps ?? 256);
  }

  private wireBytesPerSec(): number {
    // Counted over the last second WITHOUT trimming the window: this is reached through a getter, and a getter that
    // mutates is a trap for whoever reads it next. It still has to ignore entries older than a second, or a stalled
    // session would read as a healthy one — the rate would freeze at the last second it saw, which is the opposite of
    // what the number is for. The window itself is trimmed in `onTick`, the one place that can make it grow.
    const horizon = performance.now() - 1000;
    let total = 0;
    for (let i = 0; i < this.byteTimes.length; i++) {
      if (this.byteTimes[i] >= horizon) {
        total += this.byteCounts[i];
      }
    }

    return total;
  }

  /** What the server's `STATS` block says, when the catalog declares the metrics it comes from. */
  private serverStats(): SourceStats['server'] {
    const applier = this.applier;

    // `received` is "the frame just applied carried a STATS block", and a server emits one a SECOND — so it is false on
    // nine frames out of ten at 10 Hz, and the HUD, which samples four times a second, essentially never saw one. What
    // says a block has ever arrived is `tick`, which stays at the newest one (−1 before the first).
    if (applier === null || applier.stats.tick < 0) {
      return null;
    }

    const value = (name: string): number => {
      const metric = applier.plan.metricByName(name);
      return metric === null ? 0 : applier.stats.valueOf(metric);
    };

    /** A labelled metric summed over its labels: `typhon.archetype.entities` carries one value per archetype. */
    const total = (name: string): number => {
      const metric = applier.plan.metricByName(name);
      if (metric === null) {
        return 0;
      }

      let sum = 0;
      for (let i = 0; i < metric.valueCount; i++) {
        sum += applier.stats.valueOf(metric, i);
      }

      return sum;
    };
    return {
      simMs: value('typhon.tick.p50'),
      replicationMs: value('typhon.subscriptions.track.p99'),
      watched: applier.world.entityCount,
      effectiveRadius: this.effectiveRadiusM,

      // typhon.archetype.entities, not typhon.sessions: the latter is how many clients are connected, which is not the world's population by any
      // reading and was being shown to the HUD under that name. SUMMED over its labels — the metric carries one value per
      // archetype, so reading value 0 showed the world's population as the number of city NPCs in it.
      worldEntities: total('typhon.archetype.entities'),
    };
  }

  /**
   * What this session costs the server (CLI3D-06), or `null` before the first `STATS` block.
   *
   * The three `typhon.session.*` metrics are **session-scoped**: the server publishes them per session, so these are
   * this client's own numbers rather than the server's totals. `skippedFrames` and `droppedCommands` are counters and
   * are reported as such — they only ever rise, and a HUD that showed them as rates would be lying.
   */
  private sessionCost(): SessionCost | null {
    const applier = this.applier;
    if (applier === null || applier.stats.tick < 0) {
      return null;
    }

    const value = (name: string): number => {
      const metric = applier.plan.metricByName(name);
      return metric === null ? 0 : applier.stats.valueOf(metric);
    };

    return {
      rttMs: this.ping?.rttMs ?? 0,
      outBytesPerSec: value('typhon.session.outBytesPerSec'),
      skippedFrames: value('typhon.session.skippedFrames'),
      droppedCommands: value('typhon.session.droppedCommands'),
      regionsSent: this.region?.sentCount ?? 0,
      regionsSuppressed: this.region?.suppressedCount ?? 0,
      regionsRejected: this.region?.rejectedCount ?? 0,
    };
  }
}
