// 2D map (README §5.2): a coarse raster overlay (elevation, temperature, moisture, biome, water, flow), north up (row 0 =
// north, D16), river polylines on top, a camera marker with its heading, click to teleport. Roads and POIs join in M3.

import type { WorldManifest } from '../api';

const MAGIC = 0x504d5254; // "TRMP"

export interface MapRasterData {
  posts: number;
  cellM: number;
  originM: number;
  values: Float32Array;
}

/** `<base>/map/<layer>.bin` (base: a bundle base, dev host or static). */
export async function fetchMapRaster(base: string, layer: string, build: string): Promise<MapRasterData> {
  const r = await fetch(`${base}/map/${layer}.bin?b=${build}`);
  if (!r.ok) throw new Error(`map ${layer}: HTTP ${r.status}`);
  const buf = await r.arrayBuffer();
  const v = new DataView(buf);
  if (v.getUint32(0, true) !== MAGIC) throw new Error('not a TERRA map raster');
  if (v.getUint16(4, true) !== 1 || v.getUint16(6, true) !== 1) throw new Error('unknown map raster schema/type');
  const posts = v.getUint32(8, true);
  return { posts, cellM: v.getFloat64(16, true), originM: v.getFloat64(24, true), values: new Float32Array(buf.slice(32)) };
}

type Rgb = [number, number, number];

export const POI_COLORS: Record<'town' | 'fortress' | 'lair' | 'ruin', string> = {
  town: '#ffd84a',
  fortress: '#e0403a',
  lair: '#a040d0',
  ruin: '#c8c8c8',
};

export class Map2D {
  layer = 'elevation';
  showRivers = true;
  onTeleport: (x: number, z: number) => void = () => {};
  onLayerChange: (layer: string) => void = () => {};
  private readonly canvas: HTMLCanvasElement;
  private readonly ctx: CanvasRenderingContext2D;
  private readonly select: HTMLSelectElement;
  private base: ImageBitmap | null = null;
  private raster: MapRasterData | null = null;
  private world: WorldManifest | null = null;
  private readonly size: number;

  constructor(parent: HTMLElement, size = 256) {
    this.size = size;
    const box = document.createElement('div');
    box.id = 'map2d';
    this.select = document.createElement('select');
    this.select.onchange = () => {
      this.layer = this.select.value;
      this.onLayerChange(this.layer);
    };
    this.canvas = document.createElement('canvas');
    this.canvas.width = size;
    this.canvas.height = size;
    box.append(this.select, this.canvas);
    parent.append(box);
    this.ctx = this.canvas.getContext('2d')!;
    this.canvas.addEventListener('click', (e) => {
      if (!this.raster) return;
      const r = this.canvas.getBoundingClientRect();
      const span = (this.raster.posts - 1) * this.raster.cellM;
      this.onTeleport(this.raster.originM + ((e.clientX - r.left) / r.width) * span, this.raster.originM + ((e.clientY - r.top) / r.height) * span);
    });
  }

  async setRaster(data: MapRasterData, layer: string, world: WorldManifest): Promise<void> {
    this.raster = data;
    this.world = world;
    if (this.select.options.length !== world.map_layers.length) {
      this.select.replaceChildren(...world.map_layers.map((l) => new Option(l, l)));
    }
    this.select.value = layer;
    const n = data.posts;
    const palette = new Map(world.surfaces.map((s) => [s.id, hexRgb(s.color)]));
    const color = colorFor(layer, palette);
    const img = new ImageData(n, n);
    for (let k = 0; k < n * n; k++) {
      const [r, g, b] = color(data.values[k]!);
      img.data[k * 4] = r;
      img.data[k * 4 + 1] = g;
      img.data[k * 4 + 2] = b;
      img.data[k * 4 + 3] = 255;
    }
    const next = await createImageBitmap(img);
    this.base?.close(); // review: the previous bitmap's memory was never released
    this.base = next;
  }

  /** Redraws the base map, rivers and the camera marker; (dirX, dirZ) = the camera's forward direction (−Z = north = up). */
  draw(camX: number, camZ: number, dirX: number, dirZ: number, viewDistanceM: number): void {
    const c = this.ctx;
    c.clearRect(0, 0, this.size, this.size);
    if (!this.base || !this.raster) return;
    c.drawImage(this.base, 0, 0, this.size, this.size);
    const span = (this.raster.posts - 1) * this.raster.cellM;
    const toPx = (v: number) => ((v - this.raster!.originM) / span) * this.size;

    if (this.showRivers && this.world) {
      c.strokeStyle = 'rgba(40,90,200,0.9)';
      c.lineWidth = 1.2;
      for (const r of this.world.rivers) {
        c.beginPath();
        for (let k = 0; k < r.points.length; k += 2) {
          const x = toPx(r.points[k]!), y = toPx(r.points[k + 1]!);
          if (k === 0) c.moveTo(x, y);
          else c.lineTo(x, y);
        }
        c.stroke();
      }
    }

    if (this.world) {
      c.strokeStyle = 'rgba(120,80,40,0.95)';
      c.lineWidth = 1.4;
      for (const r of this.world.roads) {
        c.beginPath();
        for (let k = 0; k < r.points.length; k += 2) {
          const x = toPx(r.points[k]!), y = toPx(r.points[k + 1]!);
          if (k === 0) c.moveTo(x, y);
          else c.lineTo(x, y);
        }
        c.stroke();
      }
      for (const q of this.world.pois) {
        c.fillStyle = POI_COLORS[q.type];
        const x = toPx(q.x), y = toPx(q.z), s = q.type === 'town' ? 5 : 3.5;
        c.fillRect(x - s / 2, y - s / 2, s, s);
        c.strokeStyle = '#000';
        c.lineWidth = 0.8;
        c.strokeRect(x - s / 2, y - s / 2, s, s);
      }
    }

    const px = toPx(camX), py = toPx(camZ);
    c.lineWidth = 1;
    c.strokeStyle = 'rgba(255,255,255,0.6)';
    c.beginPath();
    c.arc(px, py, (viewDistanceM / span) * this.size, 0, Math.PI * 2);
    c.stroke();
    // Heading from the forward ray itself: map x = world x, map y = world z (row 0 = north). No yaw convention involved.
    const len = Math.hypot(dirX, dirZ) || 1;
    c.strokeStyle = '#ff3030';
    c.lineWidth = 2;
    c.beginPath();
    c.moveTo(px, py);
    c.lineTo(px + (dirX / len) * 12, py + (dirZ / len) * 12);
    c.stroke();
    c.fillStyle = '#ff3030';
    c.fillRect(px - 2, py - 2, 4, 4);
    c.lineWidth = 1;
  }
}

function colorFor(layer: string, palette: Map<number, Rgb>): (v: number) => Rgb {
  switch (layer) {
    case 'temperature':
      return (t) => ramp(t, [[-15, [60, 80, 200]], [0, [200, 220, 255]], [12, [120, 200, 120]], [25, [240, 180, 60]], [35, [200, 50, 40]]]);
    case 'moisture':
      return (m) => ramp(m, [[0, [200, 170, 110]], [0.5, [150, 200, 150]], [1, [40, 90, 200]]]);
    case 'biome':
      return (b) => palette.get(Math.round(b)) ?? [255, 0, 255];
    case 'water':
      return (k) => ([[150, 150, 140], [40, 80, 170], [70, 140, 220], [30, 110, 255]] as Rgb[])[Math.round(k)] ?? [255, 0, 255];
    case 'flow':
      return (f) => ramp(f, [[0, [20, 20, 20]], [0.5, [60, 60, 120]], [1.5, [80, 140, 255]], [3, [220, 240, 255]]]);
    default:
      return (h) =>
        h < 0
          ? ramp(-h, [[0, [70, 130, 190]], [60, [30, 70, 130]]])
          : ramp(h, [[0, [220, 210, 150]], [5, [120, 170, 80]], [150, [140, 150, 80]], [300, [140, 120, 100]], [500, [240, 240, 240]]]);
  }
}

function ramp(v: number, stops: [number, Rgb][]): Rgb {
  if (v <= stops[0]![0]) return stops[0]![1];
  for (let k = 1; k < stops.length; k++) {
    const [h1, c1] = stops[k]!;
    const [h0, c0] = stops[k - 1]!;
    if (v <= h1) {
      const t = (v - h0) / (h1 - h0);
      return [0, 1, 2].map((i) => Math.round(c0[i]! + (c1[i]! - c0[i]!) * t)) as Rgb;
    }
  }
  return stops[stops.length - 1]![1];
}

function hexRgb(hex: string): Rgb {
  const v = parseInt(hex.replace('#', ''), 16);
  return [(v >> 16) & 255, (v >> 8) & 255, v & 255];
}
