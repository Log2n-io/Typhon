import path from 'node:path';

/**
 * Where the Workbench host writes its per-start bootstrap token, in the order the Vite dev proxy reads them — the same resolution as
 * `BootstrapTokenGate.DefaultTokenDirectory` / `DataTokenDirectory` on the C# side:
 *
 * - Windows: `%LOCALAPPDATA%\Typhon\Workbench\bootstrap.token`.
 * - POSIX: `$XDG_RUNTIME_DIR/typhon/workbench/bootstrap.token` when the variable is set (per-user, 0700, cleared at logout), then
 *   `<$XDG_DATA_HOME or ~/.local/share>/Typhon/Workbench/bootstrap.token` (.NET's LocalApplicationData) — the host falls back there when it
 *   was started without the variable.
 *
 * Node-only (the dev server); pure over its inputs so it can be tested for every platform from any platform.
 */
export function bootstrapTokenPaths(platform: NodeJS.Platform, env: NodeJS.ProcessEnv, homedir: string): string[] {
  if (platform === 'win32') {
    const base = env.LOCALAPPDATA || path.win32.join(homedir, 'AppData', 'Local');
    return [path.win32.join(base, 'Typhon', 'Workbench', 'bootstrap.token')];
  }
  const paths: string[] = [];
  if (env.XDG_RUNTIME_DIR) {
    paths.push(path.posix.join(env.XDG_RUNTIME_DIR, 'typhon', 'workbench', 'bootstrap.token'));
  }
  const dataHome = env.XDG_DATA_HOME || path.posix.join(homedir, '.local', 'share');
  paths.push(path.posix.join(dataHome, 'Typhon', 'Workbench', 'bootstrap.token'));
  return paths;
}
