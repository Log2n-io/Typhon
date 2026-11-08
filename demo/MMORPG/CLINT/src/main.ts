// CLINT entry (design §2). M1: engine + scene per §1, TERRA world view from a static bundle through the AssetStore (D26),
// free camera, debug HUD.

import { ClientApp, readConfig } from './app';

const status = document.getElementById('status')!;
ClientApp.start(document.getElementById('view') as HTMLCanvasElement, document.getElementById('hud')!, readConfig(location)).then(
  (app) => {
    status.textContent = '';
    (window as unknown as { clint: ClientApp }).clint = app; // dev console access
  },
  (e) => {
    status.textContent = `CLINT failed to start: ${String(e)}`;
    console.error(e);
  },
);
