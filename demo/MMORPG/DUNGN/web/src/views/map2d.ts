// Top-down map (README §6.2): rooms by role from dungeon.json, connectors drawn from the PLACED pieces (what the
// bundle really contains, not what the layout intended). North (−Z) is up, East (+X) right (D16).

import type { CheckIssue, Manifest } from '../api';
import { type GridPiece, PieceSlot, type TilesBin } from '../bundle/codec';

export const ROLE_COLOURS: Record<string, string> = {
  entrance: '#2f6b3a',
  corridor: '#3a3f47',
  guard: '#5a3a3a',
  storage: '#5a4d35',
  quarters: '#3d4a5e',
  library: '#4b3d5e',
  treasure: '#6b5a1e',
  shrine: '#2f5a5e',
  boss: '#6b2a2a',
  exit: '#2a5a6b',
  secret: '#5e2f5a',
  stair: '#555',
};

const SERVE_COLOURS: Record<string, string> = {
  wall: '#c8c8d0',
  door: '#4cd964',
  gate: '#ffcc00',
  arch: '#5ac8fa',
  window: '#8aa0ff',
  secret: '#ff4fd8',
};

// Arms of a piece in grid directions (S=+Z, E=+X, N=−Z, W=−X), rotated by rot quarter turns.
const DIR_STEP: [number, number][] = [
  [0, 1],
  [1, 0],
  [0, -1],
  [-1, 0],
];

export class MapView {
  private readonly canvas: HTMLCanvasElement;
  level = 0;

  constructor(canvas: HTMLCanvasElement) {
    this.canvas = canvas;
  }

  draw(m: Manifest, pieces: GridPiece[], issues: CheckIssue[], free: TilesBin['free'] = []): void {
    const c = this.canvas;
    const dpr = window.devicePixelRatio || 1;
    c.width = Math.floor(c.clientWidth * dpr);
    c.height = Math.floor(c.clientHeight * dpr);
    const g = c.getContext('2d')!;
    g.setTransform(dpr, 0, 0, dpr, 0, 0);
    g.clearRect(0, 0, c.clientWidth, c.clientHeight);

    const lvl = m.levels.find((l) => l.level === this.level) ?? m.levels[0];
    if (!lvl) {
      g.fillStyle = '#9ab';
      g.font = '14px system-ui';
      g.fillText('No layout yet for this preset (layout = M2). See the graph view.', 300, 60);
      return;
    }
    const margin = 40;
    // Left: parameter panel (260 px); right: perf panel (~400 px).
    const s = Math.min((c.clientWidth - 2 * margin - 260 - 400) / lvl.width, (c.clientHeight - 2 * margin) / lvl.depth);
    const ox = 260 + margin;
    const oy = margin;
    const px = (i: number) => ox + i * s;
    const pz = (j: number) => oy + j * s;

    // Grid.
    g.strokeStyle = '#23262b';
    g.lineWidth = 1;
    for (let i = 0; i <= lvl.width; i++) line(g, px(i), pz(0), px(i), pz(lvl.depth));
    for (let j = 0; j <= lvl.depth; j++) line(g, px(0), pz(j), px(lvl.width), pz(j));

    // Rooms.
    const centre = new Map<number, [number, number]>();
    for (const r of m.rooms) {
      if (r.level !== lvl.level) continue;
      g.fillStyle = ROLE_COLOURS[r.role] ?? '#444';
      let sx = 0;
      let sz = 0;
      let n = 0;
      for (const [j, i0, i1] of r.rows as [number, number, number][]) {
        g.fillRect(px(i0), pz(j), (i1 - i0 + 1) * s, s);
        sx += ((i0 + i1 + 1) / 2) * (i1 - i0 + 1);
        sz += (j + 0.5) * (i1 - i0 + 1);
        n += i1 - i0 + 1;
      }
      centre.set(r.id, [px(sx / n), pz(sz / n)]);
      g.fillStyle = '#eee';
      g.font = '12px system-ui';
      g.textAlign = 'center';
      g.fillText(`${r.id} ${r.role}`, px(sx / n), pz(sz / n) - 10);
    }

    // Mission graph overlay: node id = room id, edges between room centres.
    for (const e of m.graph.edges) {
      const a = centre.get(e.a);
      const b = centre.get(e.b);
      if (!a || !b) continue;
      g.strokeStyle = e.kind === 'lock' ? '#ffcc00' : e.kind === 'secret' ? '#ff4fd8' : e.kind === 'one_way' ? '#5ac8fa' : '#ffffff88';
      g.lineWidth = 2;
      g.setLineDash([4, 4]);
      line(g, a[0], a[1], b[0], b[1]);
      g.setLineDash([]);
    }
    for (const node of m.graph.nodes) {
      const p = centre.get(node.id);
      if (!p || !node.key_id) continue;
      g.fillStyle = '#ffcc00';
      g.font = '12px system-ui';
      g.textAlign = 'center';
      g.fillText(`🔑${node.key_id}`, p[0], p[1] + 12);
    }

    // Placed connectors: edge pieces as segments over the half-edges they cover, joints as dots.
    for (const p of pieces) {
      if (p.level !== lvl.level || p.slot === PieceSlot.Cell) continue;
      const a = m.assets[p.asset]!;
      g.strokeStyle = SERVE_COLOURS[a.serves] ?? '#c8c8d0';
      g.lineWidth = a.serves === 'wall' ? Math.max(2, s * 0.12) : Math.max(3, s * 0.18);
      const cx = p.slot === PieceSlot.EdgeX ? p.i + 0.5 : p.i;
      const cz = p.slot === PieceSlot.EdgeZ ? p.j + 0.5 : p.j;
      for (let d = 0; d < 4; d++) {
        if ((a.covers & (1 << d)) === 0) continue;
        const [dx, dz] = DIR_STEP[(d + p.rot) & 3]!;
        line(g, px(cx), pz(cz), px(cx + dx * 0.5), pz(cz + dz * 0.5));
      }
      if (p.slot === PieceSlot.Vertex) {
        g.fillStyle = '#ff9f43';
        g.beginPath();
        g.arc(px(p.i), pz(p.j), Math.max(3, s * 0.08), 0, Math.PI * 2);
        g.fill();
      }
    }

    // Dressing: prop footprints (from their bounds and quarter turn), mounts as short ticks.
    const toPx = (x: number) => ox + (x / m.frame.cell_m) * s;
    const toPz = (z: number) => oy + (z / m.frame.cell_m) * s;
    for (const f of free) {
      if ((m.rooms[f.room - 1]?.level ?? -1) !== lvl.level) continue;
      const a = m.assets[f.asset]!;
      const [min, max] = a.bounds as [number[], number[]];
      let w = max[0]! - min[0]!;
      let d = max[2]! - min[2]!;
      if (f.rot & 1) [w, d] = [d, w];
      const mount = (f.flags & 2) !== 0;
      g.fillStyle = mount ? '#ff9a3c' : a.id.includes('chest') || a.id.includes('coin') ? '#e8c440' : '#5a8fc0';
      if (mount) {
        g.fillRect(toPx(f.x) - 2, toPz(f.z) - 2, 4, 4);
      } else {
        g.fillRect(toPx(f.x - w / 2), toPz(f.z - d / 2), (w / m.frame.cell_m) * s, (d / m.frame.cell_m) * s);
      }
    }

    // Markers.
    const MARK: Record<string, [string, string]> = {
      entrance: ['▶', '#4cd964'],
      exit: ['⏏', '#5ac8fa'],
      spawn: ['●', '#ff5a4f'],
      boss: ['☠', '#ff2d20'],
      loot: ['◆', '#ffd60a'],
      key: ['🔑', '#ffd60a'],
      lock: ['🔒', '#ffcc00'],
      secret: ['✦', '#ff4fd8'],
    };
    for (const mk of m.markers ?? []) {
      if (mk.level !== lvl.level) continue;
      if (mk.type === 'encounter' && mk.extent) {
        g.strokeStyle = '#ff5a4f66';
        g.lineWidth = 1;
        g.setLineDash([3, 3]);
        g.strokeRect(toPx(mk.position[0]! - mk.extent[0]!), toPz(mk.position[2]! - mk.extent[2]!), (2 * mk.extent[0]! / m.frame.cell_m) * s, (2 * mk.extent[2]! / m.frame.cell_m) * s);
        g.setLineDash([]);
        continue;
      }
      const sym = MARK[mk.type];
      if (!sym) continue;
      g.fillStyle = sym[1];
      g.font = `${mk.type === 'spawn' ? 10 : 14}px system-ui`;
      g.textAlign = 'center';
      g.fillText(sym[0], toPx(mk.position[0]!), toPz(mk.position[2]!) + 4);
    }

    // Stairs: on the upper level the hole (▼ down to the next level), on the lower level the ramp (arrow up the slope).
    const rise: Record<string, [number, number]> = { s: [0, 1], e: [1, 0], n: [0, -1], w: [-1, 0] };
    for (const st of m.stairs ?? []) {
      const cx = px(st.i + 0.5);
      const cz = pz(st.j + 0.5);
      g.fillStyle = '#fff';
      g.font = `${Math.max(11, Math.round(s * 0.28))}px system-ui`;
      g.textAlign = 'center';
      if (st.level_top === lvl.level) {
        g.fillText(`▼L${st.level_top + 1}`, cx, cz + 4);
      } else if (st.level_top + 1 === lvl.level) {
        const [dx, dz] = rise[st.rise]!;
        g.strokeStyle = '#fff';
        g.lineWidth = 3;
        line(g, cx - dx * s * 0.35, cz - dz * s * 0.35, cx + dx * s * 0.35, cz + dz * s * 0.35);
        g.fillText(`▲L${st.level_top}`, cx - dz * s * 0.25, cz + dx * s * 0.25 + 4);
      }
    }

    // Check failures in red.
    g.strokeStyle = '#ff3b30';
    g.lineWidth = 2;
    for (const is of issues) {
      if (is.scope === 'graph' || is.level !== lvl.level) continue; // graph issues address nodes, not cells
      g.strokeRect(px(is.i) - 4, pz(is.j) - 4, 8, 8);
    }

    // Frame legend: north up.
    g.fillStyle = '#9ab';
    g.font = '12px system-ui';
    g.textAlign = 'left';
    g.fillText(`N ↑ (−Z)   E → (+X)   level ${lvl.level}   1 cell = ${m.frame.cell_m} m`, ox, oy - 14);
  }
}

function line(g: CanvasRenderingContext2D, x0: number, y0: number, x1: number, y1: number): void {
  g.beginPath();
  g.moveTo(x0, y0);
  g.lineTo(x1, y1);
  g.stroke();
}
