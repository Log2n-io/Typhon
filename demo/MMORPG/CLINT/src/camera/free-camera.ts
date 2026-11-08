// M1 free camera: fly over the streamed world before the hero exists (M2 replaces it with the third-person camera, §7).
// Right-handed scene (D12): yaw 0 looks North (−Z), negative pitch looks down.

import { type Scene, UniversalCamera, Vector3 } from '@babylonjs/core';

export interface FreeCameraStart {
  x: number;
  y: number;
  z: number;
  yaw: number;
  pitch: number;
}

export function createFreeCamera(scene: Scene, canvas: HTMLCanvasElement, s: FreeCameraStart): UniversalCamera {
  const cam = new UniversalCamera('free', new Vector3(s.x, s.y, s.z), scene);
  cam.rotation.set(s.pitch, s.yaw, 0); // right-handed: rotation.x < 0 looks down (D12, as TERRA fly camera)
  cam.fov = (60 * Math.PI) / 180;
  cam.speed = 4;
  cam.angularSensibility = 1500;
  cam.inertia = 0.6;
  cam.keysUp = [87]; // W
  cam.keysDown = [83]; // S
  cam.keysLeft = [65]; // A
  cam.keysRight = [68]; // D
  cam.keysUpward = [69]; // E
  cam.keysDownward = [81]; // Q
  cam.attachControl(canvas, true);
  // Shift = fast travel over the 8 km bundle.
  const down = (e: KeyboardEvent) => e.key === 'Shift' && (cam.speed = 40);
  const up = (e: KeyboardEvent) => e.key === 'Shift' && (cam.speed = 4);
  window.addEventListener('keydown', down);
  window.addEventListener('keyup', up);
  cam.onDisposeObservable.addOnce(() => {
    window.removeEventListener('keydown', down);
    window.removeEventListener('keyup', up);
  });
  return cam;
}
