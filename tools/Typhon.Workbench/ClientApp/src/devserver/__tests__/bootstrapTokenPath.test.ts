import { describe, expect, it } from 'vitest';
import { bootstrapTokenPaths, readNewestToken } from '../bootstrapTokenPath';

// Pinned against the C# side (BootstrapTokenGate.DefaultTokenDirectory / DataTokenDirectory, BootstrapTokenFileModeTests): the dev proxy must
// read the file where the host wrote it. Before, POSIX read `typhon/workbench` while .NET wrote `Typhon/Workbench`, so the proxy never found it.
const BS = String.fromCharCode(92); // a backslash, spelled without an escape

describe('bootstrapTokenPaths', () => {
  it('reads %LOCALAPPDATA% on Windows', () => {
    const win = (...parts: string[]) => parts.join(BS);
    expect(
      bootstrapTokenPaths(
        'win32',
        { LOCALAPPDATA: win('C:', 'Users', 'u', 'AppData', 'Local') },
        win('C:', 'Users', 'u'),
      ),
    ).toEqual([win('C:', 'Users', 'u', 'AppData', 'Local', 'Typhon', 'Workbench', 'bootstrap.token')]);
  });

  it('reads the XDG runtime directory first, then the data directory, on POSIX', () => {
    expect(
      bootstrapTokenPaths('linux', { XDG_RUNTIME_DIR: '/run/user/1000', XDG_DATA_HOME: '/data' }, '/home/u'),
    ).toEqual(['/run/user/1000/typhon/workbench/bootstrap.token', '/data/Typhon/Workbench/bootstrap.token']);
  });

  it('falls back to ~/.local/share with the casing .NET writes', () => {
    expect(bootstrapTokenPaths('linux', {}, '/home/u')).toEqual([
      '/home/u/.local/share/Typhon/Workbench/bootstrap.token',
    ]);
    expect(bootstrapTokenPaths('darwin', { XDG_DATA_HOME: '' }, '/Users/u')).toEqual([
      '/Users/u/.local/share/Typhon/Workbench/bootstrap.token',
    ]);
  });
});

describe('readNewestToken (review 3)', () => {
  const files = (entries: Record<string, { mtime: number; text: string }>) => ({
    mtimeMs: (p: string) => entries[p]?.mtime ?? null,
    read: (p: string) => entries[p]?.text ?? null,
  });

  it('a stale runtime-directory file never shadows a fresher data-directory one', () => {
    const fs = files({ '/run/a': { mtime: 100, text: 'STALE\n' }, '/data/a': { mtime: 200, text: 'FRESH\n' } });
    expect(readNewestToken(['/run/a', '/data/a'], fs)).toBe('FRESH');
  });

  it('prefers the runtime directory on a tie, skips missing and empty files', () => {
    expect(
      readNewestToken(
        ['/run/a', '/data/a'],
        files({ '/run/a': { mtime: 5, text: 'R' }, '/data/a': { mtime: 5, text: 'D' } }),
      ),
    ).toBe('R');
    expect(readNewestToken(['/run/a', '/data/a'], files({ '/data/a': { mtime: 1, text: 'D' } }))).toBe('D');
    expect(readNewestToken(['/run/a'], files({ '/run/a': { mtime: 9, text: '  ' } }))).toBeNull();
  });
});
