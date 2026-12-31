import { describe, it, expect } from 'vitest';
import type { ObjectData, ObjectActionDef } from '$lib/types';
import { resolveFormats, useFormats, viewerFormats } from '$lib/utils/formats.svelte';
import {
  actionLabel,
  actionsWidth,
  badgeText,
  categorize,
  cycleSort,
  extensionOf,
  humanSize,
  widthCh,
  isDirectoryObject,
  isFileKind,
  kindLabel,
  listingFolder,
  lsDate,
  measureColumns,
  permOctal,
  permRuns,
  primaryAction,
  sortEntries,
  summarize,
  toFileEntry,
  type FileEntry
} from './file-entry';

useFormats(resolveFormats({ locale: 'en-US', hourCycle: 'h23' }));
const NOW = Date.parse('2026-11-17T12:00:00');

function action(actionType: string, label = actionType): ObjectActionDef {
  return { actionType, label, icon: '•', title: label } as ObjectActionDef;
}

/** A pwsh Get-ChildItem row (Linux: UnixMode, User, Group). */
function pwshFile(name: string, extra: Record<string, unknown> = {}, actions: ObjectActionDef[] = []): ObjectData {
  return {
    id: `id-${name}`,
    typeName: 'System.IO.FileInfo',
    displayName: name,
    kind: 'fileInfo',
    path: `/home/u/${name}`,
    properties: { Name: name, FullName: `/home/u/${name}`, Length: 4200, LastWriteTime: '2026-11-17T09:30:00', UnixMode: '-rw-r--r--', User: 'u', Group: 'staff', ...extra },
    actions
  } as ObjectData;
}

function pwshDir(name: string): ObjectData {
  return {
    id: `id-${name}`,
    typeName: 'System.IO.DirectoryInfo',
    displayName: name,
    kind: 'directoryInfo',
    path: `/home/u/${name}`,
    isExpandable: true,
    properties: { Name: name, FullName: `/home/u/${name}`, LastWriteTime: '2025-01-02T03:04:00', UnixMode: 'drwxr-xr-x' }
  } as ObjectData;
}

/** A ps-bash `ls` row. */
function psbashEntry(name: string, props: Record<string, unknown>): ObjectData {
  return {
    id: `pb-${name}`,
    typeName: 'PsBash.FileEntry',
    displayName: name,
    kind: 'fileEntry',
    properties: { Name: name, FullPath: `/srv/${name}`, ...props }
  } as ObjectData;
}

describe('toFileEntry', () => {
  it('reads a pwsh FileInfo row', () => {
    const e = toFileEntry(pwshFile('notes.md'), NOW);
    expect(e.name).toBe('notes.md');
    expect(e.fullPath).toBe('/home/u/notes.md');
    expect(e.isDir).toBe(false);
    expect(e.category).toBe('doc');
    expect(e.ext).toBe('md');
    expect(e.sizeBytes).toBe(4200);
    expect(`${e.sizeNum}${e.sizeUnit}`).toBe('4.1k');
    expect(e.perms).toBe('-rw-r--r--');
    expect(e.owner).toBe('u');
    expect(e.group).toBe('staff');
    expect(e.dateLabel).toBe('Nov 17, 09:30');
    expect(e.age).toBe('day');
    expect(e.suffix).toBe('');
  });

  it('reads a pwsh DirectoryInfo row as an expandable directory with no size', () => {
    const e = toFileEntry(pwshDir('src'), NOW);
    expect(e.isDir).toBe(true);
    expect(e.category).toBe('dir');
    expect(e.suffix).toBe('/');
    expect(e.sizeBytes).toBeNull();
    expect(e.listPath).toBe('/home/u/src');
    // Older than six months: the year replaces the time, like ls.
    expect(e.dateLabel).toBe('Jan 2, 2025');
  });

  it('reads a ps-bash fileEntry row', () => {
    const e = toFileEntry(psbashEntry('run.sh', { SizeBytes: 812, Permissions: '-rwxr-xr-x', Owner: 'root', Group: 'root', LastModified: '2026-11-17T11:58:00' }), NOW);
    expect(e.fullPath).toBe('/srv/run.sh');
    expect(e.isExec).toBe(true);
    expect(e.suffix).toBe('*');
    expect(e.category).toBe('exec');
    expect(e.sizeNum).toBe('812');
    expect(e.sizeUnit).toBe('');
    expect(e.owner).toBe('root');
    expect(e.age).toBe('now');
  });

  it('treats a ps-bash IsDirectory flag and a symlink mode', () => {
    expect(toFileEntry(psbashEntry('lib', { IsDirectory: true }), NOW).isDir).toBe(true);
    const link = toFileEntry(psbashEntry('current', { Permissions: 'lrwxrwxrwx' }), NOW);
    expect(link.isLink).toBe(true);
    expect(link.suffix).toBe('@');
    expect(link.category).toBe('link');
  });

  it('shows a time that names no zone as the host wrote it, whatever zone the reader chose, and names none', () => {
    const before = viewerFormats();
    useFormats({ ...before, timeZone: 'Asia/Tokyo' });
    try {
      const e = toFileEntry(psbashEntry('run.sh', { LastModified: '2026-11-17T09:58:00' }), NOW);
      expect(e.dateLabel).toBe('Nov 17, 09:58');
      expect(e.dateFull).toBe("Nov 17, 2026, 09:58:00 (the host's clock)");
    } finally {
      useFormats(before);
    }
  });

  it('marks dotfiles hidden', () => {
    expect(toFileEntry(pwshFile('.bashrc'), NOW).isHidden).toBe(true);
    expect(toFileEntry(pwshFile('bashrc'), NOW).isHidden).toBe(false);
  });
});

describe('listingFolder', () => {
  const at = (name: string, path: string) => ({ id: name, displayName: name, path, properties: { Name: name } }) as unknown as ObjectData;

  it('is the folder of the rows, whatever . and .. come first', () => {
    const rows = [at('.', '/home/me/shop'), at('..', '/home/me'), at('a.txt', '/home/me/shop/a.txt')];
    expect(listingFolder(rows)).toBe('/home/me/shop');
    expect(listingFolder([at('./', '/home/me/shop'), at('../', '/home/me'), rows[2]])).toBe('/home/me/shop');
    expect(listingFolder([rows[2]])).toBe('/home/me/shop');
    expect(listingFolder([at('.', 'C:\\shop'), at('.env', 'C:\\shop\\.env')])).toBe('C:\\shop');
  });

  it('is the folder itself when it is empty', () => {
    expect(listingFolder([at('.', '/home/me/new'), at('..', '/home/me')])).toBe('/home/me/new');
    expect(listingFolder([at('./', '/home/me/new/.')])).toBe('/home/me/new');
  });

  it('says nothing for rows without a full path', () => {
    expect(listingFolder([])).toBe('');
    expect(listingFolder([at('.', '.')])).toBe('');
  });
});

describe('classification', () => {
  it('extensionOf treats a leading dot as part of the name', () => {
    expect(extensionOf('a.tar.GZ')).toBe('gz');
    expect(extensionOf('Makefile')).toBe('');
    expect(extensionOf('.gitignore')).toBe('gitignore');
  });

  it('categorize by family', () => {
    expect(categorize('photo.PNG', false, false, false)).toBe('image');
    expect(categorize('a.zip', false, false, false)).toBe('archive');
    expect(categorize('main.ts', false, false, false)).toBe('code');
    expect(categorize('file.txt~', false, false, false)).toBe('junk');
    expect(categorize('blob', false, false, true)).toBe('exec');
    expect(categorize('blob', false, false, false)).toBe('file');
  });

  it('isFileKind accepts only file-system rows', () => {
    expect(isFileKind('fileInfo')).toBe(true);
    expect(isFileKind('fileEntry')).toBe(true);
    expect(isFileKind('directory')).toBe(false);
    expect(isFileKind('process')).toBe(false);
  });

  it('isDirectoryObject reads every producer\'s sign of a folder', () => {
    expect(isDirectoryObject(pwshDir('d'))).toBe(true);
    expect(isDirectoryObject(pwshFile('x.ts'))).toBe(false);
    expect(isDirectoryObject({ kind: 'fileEntry', properties: { IsDirectory: true } } as unknown as ObjectData)).toBe(true);
    expect(isDirectoryObject({ kind: 'fileEntry', properties: { IsDirectory: 'True' } } as unknown as ObjectData)).toBe(true);
    expect(isDirectoryObject({ kind: 'fileEntry', properties: { Permissions: 'drwxr-xr-x' } } as unknown as ObjectData)).toBe(true);
    expect(isDirectoryObject({ kind: 'fileEntry', properties: { Permissions: '-rw-r--r--' } } as unknown as ObjectData)).toBe(false);
  });

  it('kindLabel names the family and extension', () => {
    expect(kindLabel(toFileEntry(pwshFile('x.ts'), NOW))).toBe('Source code (.ts)');
    expect(kindLabel(toFileEntry(pwshDir('d'), NOW))).toBe('Folder');
  });
});

describe('sizes and dates', () => {
  it('widthCh gives a CJK character two columns', () => {
    expect(widthCh('Nov 17')).toBe(6);
    expect(widthCh('11月17日')).toBe(8);
  });

  it('humanSize follows ls -h', () => {
    expect(humanSize(0)).toEqual({ num: '0', unit: '', bucket: 'b' });
    expect(humanSize(1023).num).toBe('1,023');
    expect(humanSize(1536)).toEqual({ num: '1.5', unit: 'k', bucket: 'k' });
    expect(humanSize(20 * 1024 * 1024)).toEqual({ num: '20', unit: 'M', bucket: 'm' });
    expect(humanSize(-1).bucket).toBe('none');
  });

  it('lsDate switches to the year past six months', () => {
    expect(lsDate(Date.parse('2026-11-05T07:08:00'), NOW)).toBe('Nov 5, 07:08');
    expect(lsDate(Date.parse('2024-03-15T07:08:00'), NOW)).toBe('Mar 15, 2024');
  });
});

describe('sorting', () => {
  const entries = [
    toFileEntry(pwshFile('b.txt', { Length: 10 }), NOW),
    toFileEntry(pwshDir('zdir'), NOW),
    toFileEntry(pwshFile('a.md', { Length: 500 }), NOW),
    toFileEntry(pwshFile('c.js', { Length: 50 }), NOW)
  ];
  const names = (es: FileEntry[]) => es.map((e) => e.name);

  it('none keeps the host order and never mutates', () => {
    const out = sortEntries(entries, { key: 'none', desc: false });
    expect(names(out)).toEqual(['b.txt', 'zdir', 'a.md', 'c.js']);
    expect(out).not.toBe(entries);
  });

  it('name and extension', () => {
    expect(names(sortEntries(entries, { key: 'name', desc: false }))).toEqual(['a.md', 'b.txt', 'c.js', 'zdir']);
    expect(names(sortEntries(entries, { key: 'ext', desc: false }))).toEqual(['zdir', 'c.js', 'a.md', 'b.txt']);
  });

  it('size puts directories last in both directions', () => {
    expect(names(sortEntries(entries, { key: 'size', desc: true }))).toEqual(['a.md', 'c.js', 'b.txt', 'zdir']);
    expect(names(sortEntries(entries, { key: 'size', desc: false }))).toEqual(['b.txt', 'c.js', 'a.md', 'zdir']);
  });

  it('cycleSort: size and mtime start descending; the third click returns host order', () => {
    let s = cycleSort({ key: 'none', desc: false }, 'size');
    expect(s).toEqual({ key: 'size', desc: true });
    s = cycleSort(s, 'size');
    expect(s).toEqual({ key: 'size', desc: false });
    expect(cycleSort(s, 'size')).toEqual({ key: 'none', desc: false });
    expect(cycleSort({ key: 'none', desc: false }, 'name')).toEqual({ key: 'name', desc: false });
  });

  it('summarize counts files, folders, bytes and hidden entries', () => {
    expect(summarize([...entries, toFileEntry(pwshFile('.env', { Length: 1 }), NOW)]))
      .toEqual({ dirs: 1, files: 4, bytes: 561, hidden: 1 });
  });
});

describe('layout helpers', () => {
  it('measureColumns measures name plus suffix, and caps the name', () => {
    const es = [toFileEntry(pwshDir('src'), NOW), toFileEntry(pwshFile('x'.repeat(80)), NOW)];
    const w = measureColumns(es);
    expect(w.name).toBe(48);
    expect(w.perms).toBe(10);
    expect(measureColumns([toFileEntry(pwshDir('src'), NOW)]).name).toBe(4);
  });

  it('permRuns colours the type and each triad', () => {
    const runs = permRuns('drwxr-x---');
    expect(runs[0]).toEqual({ ch: 'd', cls: 'p-dir' });
    expect(runs.slice(1, 4).map((r) => r.cls)).toEqual(['p-r', 'p-w', 'p-x']);
    expect(runs[9]).toEqual({ ch: '-', cls: 'p-none' });
  });

  it('permOctal includes setuid / sticky', () => {
    expect(permOctal('-rwxr-xr-x')).toBe('755');
    expect(permOctal('-rw-r--r--')).toBe('644');
    expect(permOctal('-rwsr-xr-x')).toBe('4755');
    expect(permOctal('drwxrwxrwt')).toBe('1777');
    expect(permOctal('')).toBe('');
  });

  it('badgeText', () => {
    expect(badgeText(toFileEntry(pwshFile('a.json'), NOW))).toBe('JSON');
    expect(badgeText(toFileEntry(pwshFile('a.markdown'), NOW))).toBe('MAR');
    expect(badgeText(toFileEntry(pwshDir('d'), NOW))).toBe('');
  });

  it('actionsWidth grows with the widest row', () => {
    expect(actionsWidth([['view'], ['view', 'edit']])).toBeGreaterThan(actionsWidth([['view']]));
    expect(actionsWidth([])).toBeGreaterThanOrEqual(0);
  });
});

describe('actions', () => {
  it('actionLabel is short and terminal-style', () => {
    expect(actionLabel(action('download', 'Download'))).toBe('get');
    expect(actionLabel(action('database', 'Browse database'))).toBe('db');
    expect(actionLabel(action('execute', 'Open In Explorer'))).toBe('open-in-explorer');
  });

  it('primaryAction prefers view, then edit, and is null for a directory', () => {
    const both = toFileEntry(pwshFile('a.md', {}, [action('edit'), action('view')]), NOW);
    expect(primaryAction(both)?.actionType).toBe('view');
    const edit = toFileEntry(pwshFile('a.md', {}, [action('copy'), action('edit')]), NOW);
    expect(primaryAction(edit)?.actionType).toBe('edit');
    expect(primaryAction(toFileEntry(pwshFile('a.bin', {}, [action('copy')]), NOW))).toBeNull();
    expect(primaryAction(toFileEntry(pwshDir('d'), NOW))).toBeNull();
  });
});
