import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { afterEach, beforeEach, expect, it } from 'vitest';

const script = fileURLToPath(new URL('../hash-build-inputs.mjs', import.meta.url));
let root: string;

beforeEach(() => {
    root = mkdtempSync(join(tmpdir(), 'atheriz web hash '));
    mkdirSync(join(root, 'src'));
    writeFileSync(join(root, 'src', 'entry.ts'), 'export {};');
});

afterEach(() => rmSync(root, { recursive: true, force: true }));

function hash(): string {
    return execFileSync(process.execPath, [script, root], { encoding: 'utf8', timeout: 5000 }).trim();
}

it('changes the build hash when the npm lockfile changes', () => {
    const lockfile = join(root, 'package-lock.json');
    writeFileSync(lockfile, '{}');
    const original = hash();
    writeFileSync(lockfile, '{"lockfileVersion":3}');
    expect(hash()).not.toBe(original);
});

it('changes the build hash when a source file is renamed', () => {
    const original = hash();
    renameSync(join(root, 'src', 'entry.ts'), join(root, 'src', 'renamed entry.ts'));
    expect(hash()).not.toBe(original);
});

it('ignores dependency and build output files when hashing build inputs', () => {
    const original = hash();
    mkdirSync(join(root, 'node_modules'));
    writeFileSync(join(root, 'node_modules', 'package.json'), '{}');
    mkdirSync(join(root, 'dist'));
    writeFileSync(join(root, 'dist', 'index.html'), '<html></html>');
    expect(hash()).toBe(original);
});
