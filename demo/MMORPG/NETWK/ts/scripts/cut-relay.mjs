// A raw TCP relay in front of a shard, whose links can be cut on demand (RST: a link that dies, not a goodbye) to exercise resume end to end.
//   node scripts/cut-relay.mjs [--target 5410] [--listen target+2] [--control target+9]   (target+1 is the shard's bot port: avoid it)
//   curl http://127.0.0.1:<control>/cut       resets every relayed connection (HTTP /auth and WebSocket /ws alike)
//   curl http://127.0.0.1:<control>/status    open connection pairs
// Point the client at --listen instead of the shard (CLINT: SHARD_PORT=5412 for a shard on 5410).
import http from 'node:http';
import net from 'node:net';

const arg = (name, fallback) => {
  const i = process.argv.indexOf(name);
  return i >= 0 && i + 1 < process.argv.length ? Number(process.argv[i + 1]) : fallback;
};
const target = arg('--target', 5410);
const listen = arg('--listen', target + 2);
const control = arg('--control', target + 9);
const pairs = new Set();

net
  .createServer((client) => {
    const server = net.connect(target, '127.0.0.1');
    const pair = { client, server };
    pairs.add(pair);
    client.pipe(server);
    server.pipe(client);
    const drop = () => pairs.delete(pair);
    for (const s of [client, server]) {
      s.on('error', drop);
      s.on('close', drop);
    }
  })
  .listen(listen, '127.0.0.1', () => console.log(`relay 127.0.0.1:${listen} -> 127.0.0.1:${target}; control http://127.0.0.1:${control}/cut`));

http
  .createServer((req, res) => {
    if (req.url === '/cut') {
      const n = pairs.size;
      for (const { client, server } of pairs) {
        client.resetAndDestroy();
        server.resetAndDestroy();
      }

      pairs.clear();
      console.log(`cut ${n} connection pair(s)`);
      res.end(`cut ${n}\n`);
    } else {
      res.end(`open ${pairs.size}\n`);
    }
  })
  .listen(control, '127.0.0.1');
