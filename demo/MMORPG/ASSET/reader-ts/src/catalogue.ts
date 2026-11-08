/**
 * Reader of the ASSET published set (ASSET_FORMAT.md, format revision 1). No Babylon dependency: see `babylon.ts`.
 *
 * Load the catalogue once, query it by kind and tags, resolve file URLs. Never build a file name yourself (rule 6) and
 * never read a KayKit path (rule 7): the catalogue names every file.
 */

export const CATALOGUE_SCHEMA = 1;
export const DESCRIPTOR_SCHEMA = 1;
/** The highest ASSET_FORMAT.md revision this reader was written against. */
export const FORMAT_REVISION = 6;

export const KINDS = ['prop', 'character', 'animset'] as const;
export type Kind = (typeof KINDS)[number];

export type Vec3 = readonly [number, number, number];
export type Aabb = readonly [Vec3, Vec3];

export interface CatalogueAsset {
  readonly rev: number;
  readonly kind: Kind;
  readonly tags: readonly string[];
  readonly descriptor: string;
  readonly glb: string;
  readonly textures: readonly string[];
  readonly triangles: number;
  readonly bytes: number;
  readonly bounds: Aabb | null;
  /** Revision 2+: curated world-scale factor baked in the GLB; absent = 1. Informative, never rescale. */
  readonly scale?: number;
  /** Revision 3, props: ground-plane radius about the origin holding every LOD0 vertex (full visual extent), metres. */
  readonly footprint_m?: number;
  /** Revision 3, `use:scatter` props only. */
  readonly scatter?: ScatterHints;
  /** Revision 6, dungeon grid pieces: summary of the descriptor's `tile` block. */
  readonly tile?: { readonly slot: TileSlot; readonly covers?: readonly HalfEdge[]; readonly opening?: string };
  /** Revision 29: false = walk-through (absent = no collision data published yet). */
  readonly blocking?: boolean;
  /** Revision 30: the impostor array (its base id) and this variant's layer in it. */
  readonly impostor_array?: string;
  readonly impostor_layer?: number;
  /** Revision 21: curated characters: the texture-array layer their merged levels sample. */
  readonly texture_array?: { readonly array: string; readonly layer: number };
  /** Revision 24: this colour variant IS `variant_of` with its base texture UVs shifted by `variant_uv_offset`. */
  readonly variant_of?: string;
  readonly variant_uv_offset?: readonly [number, number];
  /** Revision 17: summary of the descriptor's `weapon` block, for queries without a descriptor fetch. */
  readonly weapon?: { readonly hand: WeaponHand; readonly family: WeaponFamily };
}

export type HalfEdge = '-x' | '+x' | '-z' | '+z';
export type TileSlot = 'cell' | 'edge' | 'vertex' | 'multi' | 'wall_mount' | 'free';

/** ASSET_FORMAT §5.4. Rotation q = q × 90° about +Y: +Z → +X per quarter turn. */
export interface TileBlock {
  readonly grid: { readonly cell_m: number; readonly level_m: number };
  readonly slot: TileSlot;
  readonly footprint?: readonly [number, number, number];
  readonly anchor: { readonly at: 'cell_center' | 'edge_mid' | 'vertex'; readonly offset_m: Vec3 };
  readonly covers?: readonly HalfEdge[];
  readonly opening?: 'door' | 'gate' | 'window' | 'arch';
  readonly connectors?: readonly { readonly side: HalfEdge; readonly index: number; readonly level: number; readonly type: string }[];
  readonly symmetry: 'none' | 'half' | 'quarter';
  readonly faces: 'both' | '+z';
  readonly joint_overlap_m: number;
  readonly side_overlap_m?: number;
  readonly walk: { readonly kind: 'flat' | 'ramp' | 'blocked' | 'none'; readonly height_m?: number; readonly axis?: HalfEdge; readonly from_m?: number; readonly to_m?: number };
  /** Revision 38: the moving part filling the opening (its own node); its closed volume is the `door` collider. */
  readonly opening_part?: OpeningPart;
}
export interface OpeningPart {
  readonly node: string;
  readonly motion: 'swing' | 'lift' | 'slide';
  /** swing: the hinge point (asset frame) and axis; open_deg = the allowed range, the consumer picks the side. */
  readonly hinge?: readonly [number, number, number];
  readonly axis?: readonly [number, number, number];
  readonly open_deg?: readonly [number, number];
  /** lift / slide: the travel in metres (lift: up, the opening's height). */
  readonly travel_m?: number;
}

const TURN: Record<HalfEdge, HalfEdge> = { '+z': '+x', '+x': '-z', '-z': '-x', '-x': '+z' };

/** Half-edges after q quarter turns (ASSET_FORMAT §5.4 rotation convention). */
export function rotateCovers(covers: readonly HalfEdge[], q: number): HalfEdge[] {
  const turns = ((q % 4) + 4) % 4;
  return covers.map((h) => {
    let r = h;
    for (let k = 0; k < turns; k++) r = TURN[r];
    return r;
  });
}

/** ASSET_FORMAT §4.2. `spacing_m` is a floor a placer may only raise; `scale` is relative to the published size. */
export interface ScatterHints {
  readonly spacing_m: number;
  readonly slope_max_deg: number;
  readonly align_normal: boolean;
  readonly yaw_deg: readonly [number, number];
  readonly scale: readonly [number, number];
}

export interface CatalogueTexture {
  readonly rev: number;
  readonly file: string;
  readonly bytes: number;
  readonly width: number | null;
  readonly height: number | null;
}

export interface Clip {
  readonly name: string;
  readonly duration_s: number;
  readonly channels: number;
  /** Revision 26 (AVATR's clip analysis). */
  readonly loop?: boolean;
  /** Per foot, the planted phase intervals [start, end] in 0..1 of the cycle. */
  readonly contacts?: { readonly l?: readonly (readonly [number, number])[]; readonly r?: readonly (readonly [number, number])[] };
  /** Looping travel clip: the only clips with a speed. */
  readonly locomotion?: boolean;
  /** In-place travel speed at the rig's mannequin size, m/s. Absent when unknown (never 0). */
  readonly natural_speed_mps?: number;
  /** Unit travel direction [x = the character's left, z = forward]. */
  readonly direction?: readonly [number, number];
  readonly speed_source?: 'contacts' | 'stride';
  readonly speed_note?: string;
  /** Revision 37 (AVATR A4): what the clip is, by name rule unless AVATR set it. */
  readonly category?: ClipCategory;
  readonly category_source?: 'rule' | 'avatr';
  /** Playable on the upper body while the legs run the locomotion blend space. */
  readonly upper_ok?: boolean;
  readonly upper_ok_source?: 'rule' | 'avatr';
  /** Sorted by phase. `source`: contacts / peak_speed (measured), rule (a guess), avatr (AVATR's value). */
  readonly events?: readonly ClipEvent[];
  /** Revision 39: never played (rig test poses, experimental transforms). */
  readonly excluded?: boolean;
  /** Revision 39: usable as an additive layer (reactions). */
  readonly additive_ok?: boolean;
  /** Revision 39: moving one-shots: [[phase, dx, dz]] of the hips' travel from the first frame (x left, z forward). */
  readonly displacement?: readonly (readonly [number, number, number])[];
}
export type ClipCategory = 'locomotion' | 'combat_melee' | 'combat_ranged' | 'magic' | 'react' | 'death' | 'idle' | 'emote' |
  'tool' | 'sit_lie' | 'special' | 'pose';
export interface ClipEvent {
  readonly type: 'footstep' | 'hit' | 'release' | 'cancel' | string;
  /** In [0, 1) of the clip. */
  readonly phase: number;
  readonly source: 'contacts' | 'peak_speed' | 'rule' | 'avatr';
  readonly foot?: 'l' | 'r';
  readonly joint?: string;
}

/** Region vocabulary (ASSET_FORMAT §5.2, revision 14); unknown values are skipped, never guessed (rule 3). */
export type Region = 'skin' | 'hair' | 'shirt' | 'pants' | 'accent' | 'metal' | 'fixed';

/** Revision 17: held props (ASSET_FORMAT §5.5). */
export type WeaponHand = 'main' | 'off' | 'both';
export type WeaponFamily = '1h' | '2h' | 'dual' | 'bow' | 'crossbow' | 'rifle' | 'pistol' | 'shotgun' | 'heavy' | 'thrown' | 'staff' | 'wand' | 'shield' | 'unarmed' | 'tool';
export interface WeaponBlock {
  readonly hand: WeaponHand;
  readonly family: WeaponFamily;
  /** Transform from the hand slot to the prop: identity until AVATR verifies it (`grip_verified`). */
  readonly grip: { readonly pos: readonly [number, number, number]; readonly rot: readonly [number, number, number, number] };
  readonly grip_verified: boolean;
  /** Revision 19: uniform scale while held (the published size is the world size); absent = 1. */
  readonly hand_scale?: number;
  /** Revision 23: scale in the other rigs' hands ({large: 2.41} for Medium props); multiplies hand_scale. */
  readonly hand_scale_by_rig?: Readonly<Partial<Record<'medium' | 'large', number>>>;
  readonly for_rig: 'medium' | 'large';
  /** Revision 29: the prop's rotation relative to its hip socket while sheathed (x, y, z, w). */
  readonly sheath_rot?: readonly [number, number, number, number];
  /** Revision 20: the socket the prop rests in when not held. */
  readonly sheath?: 'back' | 'hip.r' | 'hip.l';
}

/** Revision 20 (ASSET_FORMAT §5.2). */
export type PartSlot = 'body' | 'head' | 'arm.l' | 'arm.r' | 'leg.l' | 'leg.r' | 'headwear' | 'face' | 'neck' | 'back' | 'shoulder.l' | 'shoulder.r' | 'waist' | 'tail' | 'extra';
export interface PartSlotEntry { readonly node: string; readonly slot: PartSlot; readonly replaces?: readonly PartSlot[]; readonly requires?: readonly PartSlot[] }
/** Offset from `joint` in its bind frame (metres; quaternion x, y, z, w). */
export interface Socket { readonly joint: string; readonly pos: readonly [number, number, number]; readonly rot: readonly [number, number, number, number]; readonly socket_verified: boolean }

/** Revision 29 (ASSET_FORMAT §5.6): a measured collision primitive, asset frame, true vertical extent. Revision 35:
 *  `shape: 'ramp'` (role `floor`): a walk surface linear from `from` to `to` (points on the surface, centre line), `width`
 *  across, horizontal perpendicular to from→to; no `center`. */
export interface Collider {
  readonly role: 'obstacle' | 'wall' | 'floor' | 'door';
  /** Revision 55: `obb` = an upright oriented box: `center`, `half` (along its own x, y, z), `axis_x`. */
  readonly shape: 'box' | 'cylinder' | 'ramp' | 'obb';
  /** Revision 55, `obb`: half-extents along the box's own axes (x along, y up, z across). */
  readonly half?: readonly [number, number, number];
  /** Revision 55, `obb`: the box's local +x in asset space as [x, z], unit, float32. Local +z = [-axis_x[1], axis_x[0]].
   *  No angle: use only + - x on it (D4/D7); a quarter turn maps [a, b] to [b, -a]. */
  readonly axis_x?: readonly [number, number];
  readonly center?: readonly [number, number, number];
  readonly size?: readonly [number, number, number];
  readonly radius?: number;
  readonly height?: number;
  readonly from?: readonly [number, number, number];
  readonly to?: readonly [number, number, number];
  readonly width?: number;
}
export interface PickShape { readonly shape: 'box'; readonly center: readonly [number, number, number]; readonly size: readonly [number, number, number] }

export interface Descriptor {
  readonly schema: number;
  readonly id: string;
  readonly rev: number;
  readonly kind: Kind;
  readonly pack: string;
  readonly processed: boolean;
  readonly tags: readonly string[];
  readonly source: { readonly collection: string; readonly file: string; readonly license: string };
  readonly render: {
    readonly glb: string;
    readonly bytes: number;
    readonly triangles: number;
    readonly vertices: number;
    readonly draw_calls: number;
    readonly textures: readonly string[];
    readonly embedded_textures: number;
    /** LOD0 first; a curated tree's last entry is its impostor: `{node: null, kind: 'impostor'}` (§5.1, §5.3). */
    readonly lods: readonly { readonly node: string | null; readonly kind?: 'impostor'; readonly triangles: number; readonly vertices?: number; readonly error_m: number }[];
  };
  readonly bounds: { readonly render: Aabb | null };
  /** Revision 5, curated trees (§5.3). */
  readonly impostor?: {
    readonly albedo: string;
    readonly normal: string;
    readonly grid: readonly [number, number];
    readonly view_px: number;
    readonly yaws: number;
    readonly elevations_deg: readonly number[];
    readonly top: boolean;
    readonly center: Vec3;
    readonly radius: number;
  };
  /** Revision 6 (§5.4). */
  readonly tile?: TileBlock;
  readonly mount?: { readonly anchor: 'wall_face' | 'edge_mid' | 'vertex'; readonly height_m: number; readonly depth_m: number };
  /** Revision 56: `emissive: 'flags'` = the flame's vertices carry `_FLAGS` R = 1 (shade them emissive, e.g.
   *  FlagsMaterialPlugin); `pos` is then the flame's centre and `estimated` false. */
  readonly light?: {
    readonly pos: Vec3; readonly radius_m: number; readonly color: Vec3; readonly estimated: boolean; readonly emissive?: 'flags';
  };
  readonly rig?: { readonly name: 'medium' | 'large' | null; readonly joints: readonly string[]; readonly rest_differs: readonly string[] };
  readonly parts?: readonly string[];
  /** Revision 17, held props. */
  readonly weapon?: WeaponBlock;
  /** Revision 29, curated props: movement colliders (empty = walk-through), pick shapes, explicit blocking. */
  readonly colliders?: readonly Collider[];
  /** Revision 55: on a descriptor whose `colliders` hold an `obb`, the full axis-aligned set (the structure raster):
   *  a consumer that cannot read `obb` uses this one. */
  readonly colliders_aabb?: readonly Collider[];
  readonly pick?: readonly PickShape[];
  readonly blocking?: boolean;
  /** Revision 20, curated characters. */
  readonly part_slots?: readonly PartSlotEntry[];
  /** Revision 20, curated characters: `hand.r`, `hand.l`, `back`, `hip.r`, `hip.l`, `overhead`. */
  readonly sockets?: Readonly<Record<string, Socket>>;
  /** Revision 14, curated characters: the atlas's colour cells labelled by region (ASSET_FORMAT §5.2). `rect` in the
   * atlas UV space (= lod0's texture's), `painted` = a reserved cell of an untextured material (always `fixed`). */
  readonly regions?: {
    readonly atlas: string;
    readonly grid_px: readonly [number, number] | null;
    readonly cells: readonly {
      readonly rect: readonly [number, number, number, number];
      readonly region: Region;
      readonly painted?: string;
      /** Revision 15: mean linear Rec. 709 luminance over the cell (the region-remap denominator). */
      readonly base_lum?: number;
      /** Revision 15: linear RGB of the gradient's first / last row (central half of the cell). */
      readonly top?: readonly [number, number, number];
      readonly bottom?: readonly [number, number, number];
    }[];
  };
  readonly clips?: readonly Clip[];
}

/** Every condition must hold. `tags`: all of them; `anyTags`: at least one. */
export interface AssetQuery {
  readonly kind?: Kind;
  readonly tags?: readonly string[];
  readonly anyTags?: readonly string[];
  readonly idPrefix?: string;
}

export class AssetFormatError extends Error {
  override readonly name = 'AssetFormatError';
}

export class UnknownAssetError extends Error {
  override readonly name = 'UnknownAssetError';
  readonly id: string;
  constructor(id: string) {
    super(`unknown asset id '${id}'`);
    this.id = id;
  }
}

/**
 * Revision 62 (D26, CLINT): every byte the reader reads (catalogue, descriptors, GLBs, textures, KTX2 layers, decoders)
 * goes through one function. Rejects on any failure (HTTP status included). The client passes its persistent store.
 */
export type FetchBytes = (url: string) => Promise<ArrayBuffer>;

/** The default FetchBytes: the global fetch, rejecting on a non-2xx status. */
export const networkFetchBytes: FetchBytes = async (url) => {
  const res = await fetch(url);
  if (!res.ok) throw new AssetFormatError(`GET ${url}: HTTP ${res.status}`);
  return res.arrayBuffer();
};


export interface LoadOptions {
  /** Pin a catalogue version (what a server announces). Default: follow `catalogue.json`. */
  readonly version?: number;
  /** Revision 62 (D26): the one byte source for everything this catalogue's helpers read. Default: the network. */
  readonly fetchBytes?: FetchBytes;
  /** Called for each entry skipped by rule 3 (unknown kind). Default: console.warn. */
  readonly onSkip?: (id: string, reason: string) => void;
}

/** Revision 21 (27: max_mip): one character texture array, each layer its own KTX2 file at `size`. */
export interface TextureArrayManifest {
  readonly size: number;
  /** Layer files in layer order. */
  readonly layers: readonly string[];
  /** Last mip level whose smallest swatch cell is still >= 4 texels: clamp the sampler's max LOD to it. */
  readonly max_mip?: number;
}

/** Revision 30: one colour family's impostor albedo atlases as array layers, and their shared normal atlas. */
export interface ImpostorArrayManifest {
  readonly width: number;
  readonly height: number;
  readonly albedo: readonly string[];
  readonly normal: string;
}

/** Revision 57: the one atlas layout every impostor of the catalogue shares (the build refuses a second one; a change
 *  is a format revision). width = grid[0] x view_px, height = grid[1] x view_px, for the albedo and normal atlases. */
export interface ImpostorLayout {
  readonly grid: readonly [number, number];
  readonly view_px: number;
  readonly yaws: number;
  readonly elevations_deg: readonly number[];
  readonly top: boolean;
  readonly width: number;
  readonly height: number;
}

interface RawCatalogue {
  schema: number;
  version: number;
  format_revision: number;
  assets: Record<string, CatalogueAsset & { kind: string }>;
  textures: Record<string, CatalogueTexture>;
  texture_arrays?: Record<string, TextureArrayManifest>;
  impostor_arrays?: Record<string, ImpostorArrayManifest>;
  impostor_layout?: ImpostorLayout;
  sha256: Record<string, string>;
}

function joinUrl(base: string, name: string): string {
  return base.endsWith('/') ? base + name : `${base}/${name}`;
}

async function getJson(fetchBytes: FetchBytes, url: string): Promise<unknown> {
  return JSON.parse(new TextDecoder().decode(await fetchBytes(url))) as unknown;
}

function checkSchema(obj: unknown, expected: number, what: string): void {
  const schema = (obj as { schema?: unknown } | null)?.schema;
  if (schema !== expected) {
    throw new AssetFormatError(`${what}: schema ${String(schema)} is not ${expected} (rule 1: refused)`);
  }
}

const KIND_SET: ReadonlySet<string> = new Set(KINDS);

export class AssetCatalogue {
  private readonly descriptors = new Map<string, Promise<Descriptor>>();

  /** Base URL of the published folder, ending with '/'. */
  readonly baseUrl: string;
  readonly version: number;
  readonly formatRevision: number;
  private readonly assets: ReadonlyMap<string, CatalogueAsset>;
  readonly textures: ReadonlyMap<string, CatalogueTexture>;
  readonly sha256: Readonly<Record<string, string>>;
  /** Revision 21: the character texture arrays by key (`char512`, `char1024`). */
  readonly textureArrays: ReadonlyMap<string, TextureArrayManifest>;
  /** Revision 30: impostor arrays by base id. */
  readonly impostorArrays: ReadonlyMap<string, ImpostorArrayManifest>;
  /** Revision 57: the impostor atlas layout, null when the catalogue has no impostors (or predates revision 57). */
  readonly impostorLayout: ImpostorLayout | null;
  /** Revision 62 (D26): what loadAssetContainer, the texture arrays and the decoders read through. */
  readonly fetchBytes: FetchBytes;
  /** True when the caller injected `fetchBytes` (the decoders are then read through it too, as blob: URLs). */
  readonly injectedFetchBytes: boolean;

  // Explicit fields, no parameter properties: the reader stays `erasableSyntaxOnly` clean (DUNGN, consumers with the flag).
  private constructor(
    baseUrl: string,
    version: number,
    formatRevision: number,
    assets: ReadonlyMap<string, CatalogueAsset>,
    textures: ReadonlyMap<string, CatalogueTexture>,
    sha256: Readonly<Record<string, string>>,
    textureArrays: ReadonlyMap<string, TextureArrayManifest> = new Map(),
    impostorArrays: ReadonlyMap<string, ImpostorArrayManifest> = new Map(),
    impostorLayout: ImpostorLayout | null = null,
    fetchBytes: FetchBytes | null = null,
  ) {
    this.fetchBytes = fetchBytes ?? networkFetchBytes;
    this.injectedFetchBytes = fetchBytes !== null;
    this.baseUrl = baseUrl;
    this.version = version;
    this.formatRevision = formatRevision;
    this.assets = assets;
    this.textures = textures;
    this.sha256 = sha256;
    this.textureArrays = textureArrays;
    this.impostorArrays = impostorArrays;
    this.impostorLayout = impostorLayout;
  }

  /** Loads the catalogue from `baseUrl` (e.g. `http://127.0.0.1:5300/`). */
  static async load(baseUrl: string, options: LoadOptions = {}): Promise<AssetCatalogue> {
    const fetchFn = options.fetchBytes ?? networkFetchBytes;
    const base = baseUrl.endsWith('/') ? baseUrl : `${baseUrl}/`;
    let file: string;
    if (options.version === undefined) {
      const pointer = await getJson(fetchFn, joinUrl(base, 'catalogue.json'));
      checkSchema(pointer, CATALOGUE_SCHEMA, 'catalogue.json');
      file = (pointer as { catalogue: string }).catalogue;
    } else {
      file = `catalogue-${options.version}.json`; // the one name ASSET_FORMAT §3 defines for a pinned version
    }
    return AssetCatalogue.fromJson(base, await getJson(fetchFn, joinUrl(base, file)), options.fetchBytes, options.onSkip);
  }

  /** Builds a catalogue from an already-fetched `catalogue-<N>.json` body. */
  static fromJson(
    baseUrl: string,
    raw: unknown,
    fetchBytes?: FetchBytes,
    onSkip?: (id: string, reason: string) => void,
  ): AssetCatalogue {
    checkSchema(raw, CATALOGUE_SCHEMA, 'catalogue');
    const cat = raw as RawCatalogue;
    const skip = onSkip ?? ((id, reason) => console.warn(`asset ${id} skipped: ${reason}`));
    const assets = new Map<string, CatalogueAsset>();
    for (const [id, entry] of Object.entries(cat.assets)) {
      if (!KIND_SET.has(entry.kind)) {
        skip(id, `unknown kind '${entry.kind}'`); // rule 3: never guess
        continue;
      }
      assets.set(id, entry as CatalogueAsset);
    }
    const base = baseUrl.endsWith('/') ? baseUrl : `${baseUrl}/`;
    return new AssetCatalogue(
      base,
      cat.version,
      cat.format_revision,
      assets,
      new Map(Object.entries(cat.textures ?? {})),
      cat.sha256 ?? {},
      new Map(Object.entries(cat.texture_arrays ?? {})),
      new Map(Object.entries(cat.impostor_arrays ?? {})),
      cat.impostor_layout ?? null,
      fetchBytes ?? null,
    );
  }

  get size(): number {
    return this.assets.size;
  }

  has(id: string): boolean {
    return this.assets.has(id);
  }

  get(id: string): CatalogueAsset {
    const entry = this.assets.get(id);
    if (!entry) {
      throw new UnknownAssetError(id);
    }
    return entry;
  }

  ids(): IterableIterator<string> {
    return this.assets.keys();
  }

  /** Matching `[id, entry]` pairs, sorted by id. */
  query(q: AssetQuery = {}): [string, CatalogueAsset][] {
    const out: [string, CatalogueAsset][] = [];
    for (const [id, a] of this.assets) {
      if (q.kind !== undefined && a.kind !== q.kind) continue;
      if (q.idPrefix !== undefined && !id.startsWith(q.idPrefix)) continue;
      if (q.tags && !q.tags.every((t) => a.tags.includes(t))) continue;
      if (q.anyTags && q.anyTags.length > 0 && !q.anyTags.some((t) => a.tags.includes(t))) continue;
      out.push([id, a]);
    }
    out.sort((x, y) => (x[0] < y[0] ? -1 : x[0] > y[0] ? 1 : 0));
    return out;
  }

  /** Every distinct value of a tag namespace (`pack`, `variant`, …), sorted. */
  tagValues(namespace: string): string[] {
    const prefix = `${namespace}:`;
    const values = new Set<string>();
    for (const a of this.assets.values()) {
      for (const t of a.tags) {
        if (t.startsWith(prefix)) values.add(t.slice(prefix.length));
      }
    }
    return [...values].sort();
  }

  /** Absolute URL of a published file name taken from this catalogue. */
  url(fileName: string): string {
    return this.baseUrl + fileName;
  }

  glbUrl(id: string): string {
    return this.url(this.get(id).glb);
  }

  /** The asset's descriptor, fetched once and cached. */
  descriptor(id: string): Promise<Descriptor> {
    let p = this.descriptors.get(id);
    if (!p) {
      const url = this.url(this.get(id).descriptor);
      p = getJson(this.fetchBytes, url).then((d) => {
        checkSchema(d, DESCRIPTOR_SCHEMA, url);
        return d as Descriptor;
      });
      p.catch(() => this.descriptors.delete(id)); // a failed fetch may be retried
      this.descriptors.set(id, p);
    }
    return p;
  }
}

/** Revision 55: a point's (x, z) in an `obb` collider's frame: [u along axis_x, w along local +z]. + - x only (D4). */
export function obbLocal(c: Collider, x: number, z: number): [number, number] {
  const [ax, az] = c.axis_x!;
  const dx = x - c.center![0];
  const dz = z - c.center![2];
  return [dx * ax + dz * az, -dx * az + dz * ax];
}

/** Revision 55: the world (x, z) of a point given in an `obb` collider's frame (u along axis_x, w along local +z). */
export function obbWorld(c: Collider, u: number, w: number): [number, number] {
  const [ax, az] = c.axis_x!;
  return [c.center![0] + u * ax - w * az, c.center![2] + u * az + w * ax];
}

/** Revision 55: true when the point lies inside the `obb` collider (faces included). */
export function obbContains(c: Collider, p: readonly [number, number, number]): boolean {
  const [u, w] = obbLocal(c, p[0], p[2]);
  const h = c.half!;
  return Math.abs(u) <= h[0] && Math.abs(p[1] - c.center![1]) <= h[1] && Math.abs(w) <= h[2];
}
