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
}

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
  readonly light?: { readonly pos: Vec3; readonly radius_m: number; readonly color: Vec3; readonly estimated: boolean };
  readonly rig?: { readonly name: 'medium' | 'large' | null; readonly joints: readonly string[]; readonly rest_differs: readonly string[] };
  readonly parts?: readonly string[];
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

type Fetch = (url: string) => Promise<{ ok: boolean; status: number; json(): Promise<unknown> }>;

export interface LoadOptions {
  /** Pin a catalogue version (what a server announces). Default: follow `catalogue.json`. */
  readonly version?: number;
  /** Injected fetch (tests, Node). Default: the global one. */
  readonly fetch?: Fetch;
  /** Called for each entry skipped by rule 3 (unknown kind). Default: console.warn. */
  readonly onSkip?: (id: string, reason: string) => void;
}

interface RawCatalogue {
  schema: number;
  version: number;
  format_revision: number;
  assets: Record<string, CatalogueAsset & { kind: string }>;
  textures: Record<string, CatalogueTexture>;
  sha256: Record<string, string>;
}

function joinUrl(base: string, name: string): string {
  return base.endsWith('/') ? base + name : `${base}/${name}`;
}

async function getJson(fetchFn: Fetch, url: string): Promise<unknown> {
  const res = await fetchFn(url);
  if (!res.ok) {
    throw new AssetFormatError(`GET ${url}: HTTP ${res.status}`);
  }
  return res.json();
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
  private readonly fetchFn: Fetch;

  // Explicit fields, no parameter properties: the reader stays `erasableSyntaxOnly` clean (DUNGN, consumers with the flag).
  private constructor(
    baseUrl: string,
    version: number,
    formatRevision: number,
    assets: ReadonlyMap<string, CatalogueAsset>,
    textures: ReadonlyMap<string, CatalogueTexture>,
    sha256: Readonly<Record<string, string>>,
    fetchFn: Fetch,
  ) {
    this.baseUrl = baseUrl;
    this.version = version;
    this.formatRevision = formatRevision;
    this.assets = assets;
    this.textures = textures;
    this.sha256 = sha256;
    this.fetchFn = fetchFn;
  }

  /** Loads the catalogue from `baseUrl` (e.g. `http://127.0.0.1:5300/`). */
  static async load(baseUrl: string, options: LoadOptions = {}): Promise<AssetCatalogue> {
    const fetchFn: Fetch = options.fetch ?? ((url) => fetch(url));
    const base = baseUrl.endsWith('/') ? baseUrl : `${baseUrl}/`;
    let file: string;
    if (options.version === undefined) {
      const pointer = await getJson(fetchFn, joinUrl(base, 'catalogue.json'));
      checkSchema(pointer, CATALOGUE_SCHEMA, 'catalogue.json');
      file = (pointer as { catalogue: string }).catalogue;
    } else {
      file = `catalogue-${options.version}.json`; // the one name ASSET_FORMAT §3 defines for a pinned version
    }
    return AssetCatalogue.fromJson(base, await getJson(fetchFn, joinUrl(base, file)), fetchFn, options.onSkip);
  }

  /** Builds a catalogue from an already-fetched `catalogue-<N>.json` body. */
  static fromJson(baseUrl: string, raw: unknown, fetchFn: Fetch, onSkip?: (id: string, reason: string) => void): AssetCatalogue {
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
      fetchFn,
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
      p = getJson(this.fetchFn, url).then((d) => {
        checkSchema(d, DESCRIPTOR_SCHEMA, url);
        return d as Descriptor;
      });
      p.catch(() => this.descriptors.delete(id)); // a failed fetch may be retried
      this.descriptors.set(id, p);
    }
    return p;
  }
}
