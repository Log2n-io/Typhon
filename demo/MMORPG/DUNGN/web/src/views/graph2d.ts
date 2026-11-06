// Mission graph view (README §6.2 overlay of the graph): nodes in columns by progress depth, coloured by role;
// edges by kind (open, lock + id, secret dashed, one-way arrow, stair ⇅); keys shown on the node that holds them.

import type { CheckIssue, Manifest } from '../api';
import { ROLE_COLOURS } from './map2d';

export const EDGE_COLOURS: Record<string, string> = {
  open: '#8a93a0',
  lock: '#ffcc00',
  secret: '#ff4fd8',
  one_way: '#5ac8fa',
};

export class GraphView {
  private readonly canvas: HTMLCanvasElement;

  constructor(canvas: HTMLCanvasElement) {
    this.canvas = canvas;
  }

  draw(m: Manifest, issues: CheckIssue[]): void {
    const c = this.canvas;
    const dpr = window.devicePixelRatio || 1;
    c.width = Math.floor(c.clientWidth * dpr);
    c.height = Math.floor(c.clientHeight * dpr);
    const g = c.getContext('2d')!;
    g.setTransform(dpr, 0, 0, dpr, 0, 0);
    g.clearRect(0, 0, c.clientWidth, c.clientHeight);

    const nodes = m.graph.nodes;
    const columns = new Map<number, typeof nodes>();
    for (const n of nodes) {
      let col = columns.get(n.depth);
      if (!col) columns.set(n.depth, (col = []));
      col.push(n);
    }
    const maxDepth = Math.max(...columns.keys());
    const maxRows = Math.max(...[...columns.values()].map((col) => col.length));
    const left = 300;
    const top = 50;
    const w = c.clientWidth - left - 420; // keep clear of the perf panel (top right)
    const h = c.clientHeight - top - 60;
    const dx = maxDepth > 0 ? w / maxDepth : 0;
    const dy = h / Math.max(1, maxRows);
    const r = Math.max(10, Math.min(22, dx * 0.25, dy * 0.3));
    const pos = new Map<number, [number, number]>();
    for (const [depth, col] of columns) {
      col.sort((a, b) => a.level - b.level || a.id - b.id);
      col.forEach((n, k) => pos.set(n.id, [left + depth * dx, top + (k + 0.5) * dy + (maxRows - col.length) * dy * 0.5]));
    }

    // Edges.
    for (const e of m.graph.edges) {
      const [ax, ay] = pos.get(e.a)!;
      const [bx, by] = pos.get(e.b)!;
      g.strokeStyle = EDGE_COLOURS[e.kind] ?? '#888';
      g.lineWidth = e.stair ? 5 : 2.5;
      g.setLineDash(e.kind === 'secret' ? [6, 5] : []);
      g.beginPath();
      g.moveTo(ax, ay);
      g.lineTo(bx, by);
      g.stroke();
      g.setLineDash([]);
      const mx = (ax + bx) / 2;
      const my = (ay + by) / 2;
      if (e.kind === 'one_way') arrow(g, ax, ay, bx, by, r);
      const tags = [e.kind === 'lock' ? `🔒${e.lock_id}` : '', e.stair ? '⇅' : ''].filter(Boolean).join(' ');
      if (tags) {
        g.fillStyle = '#fff';
        g.font = '12px system-ui';
        g.textAlign = 'center';
        g.fillText(tags, mx, my - 6);
      }
    }

    // Nodes.
    const bad = new Set(issues.filter((i) => i.scope === 'graph' && i.code !== 'lock-without-key').map((i) => i.i));
    for (const n of nodes) {
      const [x, y] = pos.get(n.id)!;
      g.fillStyle = ROLE_COLOURS[n.role] ?? '#444';
      g.strokeStyle = bad.has(n.id) ? '#ff3b30' : '#ddd';
      g.lineWidth = bad.has(n.id) ? 3 : 1;
      g.beginPath();
      g.arc(x, y, r, 0, Math.PI * 2);
      g.fill();
      g.stroke();
      g.fillStyle = '#fff';
      g.font = `${Math.round(r * 0.6)}px system-ui`;
      g.textAlign = 'center';
      g.fillText(String(n.id), x, y + r * 0.2);
      g.font = '11px system-ui';
      g.fillStyle = '#bbb';
      g.fillText(`${n.role}${n.key_id ? ` 🔑${n.key_id}` : ''}`, x, y + r + 12);
      g.fillText(`L${n.level} t${n.tier}`, x, y + r + 24);
    }

    const locks = m.graph.edges.filter((e) => e.kind === 'lock').length;
    const loops = m.graph.edges.length - nodes.length + 1;
    g.fillStyle = '#9ab';
    g.font = '12px system-ui';
    g.textAlign = 'left';
    g.fillText(
      `mission graph · ${nodes.length} rooms · ${locks} locks · ${loops} loops · ${m.graph.levels} levels · columns = progress depth`,
      left,
      top - 24,
    );
  }
}

function arrow(g: CanvasRenderingContext2D, ax: number, ay: number, bx: number, by: number, r: number): void {
  const a = Math.atan2(by - ay, bx - ax);
  const tx = bx - Math.cos(a) * (r + 2);
  const ty = by - Math.sin(a) * (r + 2);
  g.fillStyle = g.strokeStyle as string;
  g.beginPath();
  g.moveTo(tx, ty);
  g.lineTo(tx - Math.cos(a - 0.4) * 12, ty - Math.sin(a - 0.4) * 12);
  g.lineTo(tx - Math.cos(a + 0.4) * 12, ty - Math.sin(a + 0.4) * 12);
  g.closePath();
  g.fill();
}
