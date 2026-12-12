import { execFileSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';

const repository = process.env.XTERM_OVERLAY_SOURCE || 'https://github.com/electroglyph/xterm.js.git';
const branch = 'overlay';
const webclient = path.resolve(import.meta.dirname, '..');
const modules = path.join(webclient, 'node_modules');
const scope = path.join(modules, '@xterm');
const revisionFile = path.join(modules, '.xterm-overlay-revision');
const addons = ['fit', 'unicode11', 'web-links', 'webgl'];
const packages = [
    ['xterm', '.', 'lib'],
    ['headless', 'headless', 'lib-headless'],
    ...addons.map(addon => [`addon-${addon}`, `addons/addon-${addon}`, 'lib']),
];

function run(command, args, cwd) {
    execFileSync(command, args, { cwd, stdio: 'inherit', timeout: 180_000 });
}

function npm(args, cwd) {
    if (process.platform === 'win32') {
        run('cmd.exe', ['/d', '/c', 'npm', ...args], cwd);
    } else {
        run('npm', args, cwd);
    }
}

function git(args, cwd) {
    return execFileSync('git', args, { cwd, encoding: 'utf8', timeout: 30_000 }).trim();
}

function checkRevision(revision) {
    if (!/^[a-f0-9]{40}$/.test(revision)) {
        throw new Error(`Cannot resolve the xterm.js ${branch} branch on ${repository}`);
    }
    return revision;
}

if (process.argv.includes('--record-build')) {
    const revision = checkRevision(readFileSync(revisionFile, 'utf8').trim());
    writeFileSync(path.join(webclient, 'dist', '.xterm-overlay-revision'), revision + '\n');
    process.exit(0);
}

const latest = checkRevision(git(['ls-remote', '--exit-code', repository, `refs/heads/${branch}`]).split(/\s/)[0]);
if (process.argv.includes('--revision')) {
    console.log(latest);
    process.exit(0);
}

if (existsSync(revisionFile) && readFileSync(revisionFile, 'utf8').trim() === latest &&
    packages.every(([name]) => existsSync(path.join(scope, name, 'package.json')))) {
    process.exit(0);
}

// Isolate TypeScript resolution from the webclient's installed @xterm declarations.
const scratch = mkdtempSync(path.join(tmpdir(), 'xterm-overlay-build-'));
try {
    const source = path.join(scratch, 'source');
    run('git', ['clone', '--quiet', '--depth', '1', '--branch', branch, '--single-branch', repository, source]);
    const revision = checkRevision(git(['rev-parse', 'HEAD'], source));
    console.log(`Building xterm.js ${branch} (${revision.slice(0, 9)})`);
    npm(['ci', '--ignore-scripts', '--include=dev', '--no-audit', '--no-fund'], source);
    npm(['run', 'build'], source);
    npm(['run', 'esbuild-package'], source);
    npm(['run', 'esbuild-package-headless-only'], source);
    npm(['exec', '--', 'webpack'], source);
    npm(['exec', '--', 'webpack', '--config', 'webpack.config.headless.js'], source);
    for (const addon of addons) {
        npm(['run', 'package'], path.join(source, 'addons', `addon-${addon}`));
    }

    mkdirSync(scope, { recursive: true });
    // Prepare all packages before replacing any installed files.
    const staged = mkdtempSync(path.join(modules, '.xterm-overlay-'));
    try {
        for (const [name, subpath, lib] of packages) {
            const dir = path.join(source, subpath);
            const target = path.join(staged, name);
            const manifest = JSON.parse(readFileSync(path.join(dir, 'package.json'), 'utf8'));
            for (const key of ['scripts', 'devDependencies', 'workspaces', 'overrides', 'private']) {
                delete manifest[key];
            }
            manifest.repository = { type: 'git', url: repository };
            manifest.gitHead = revision;
            mkdirSync(path.join(target, 'typings'), { recursive: true });
            writeFileSync(path.join(target, 'package.json'), JSON.stringify(manifest, null, 2) + '\n');
            cpSync(path.join(dir, lib), path.join(target, lib), { recursive: true });
            cpSync(path.join(name === 'headless' ? source : dir, manifest.types), path.join(target, manifest.types));
            cpSync(path.join(source, 'LICENSE'), path.join(target, 'LICENSE'));
            if (name === 'xterm') {
                cpSync(path.join(source, 'css'), path.join(target, 'css'), { recursive: true });
            }
        }
        rmSync(revisionFile, { force: true });
        for (const [name] of packages) {
            const target = path.join(scope, name);
            rmSync(target, { recursive: true, force: true });
            renameSync(path.join(staged, name), target);
        }
        // Vite's dependency cache normally invalidates when the lockfile changes.
        rmSync(path.join(modules, '.vite'), { recursive: true, force: true });
        writeFileSync(revisionFile, revision + '\n');
    } finally {
        rmSync(staged, { recursive: true, force: true });
    }
} finally {
    rmSync(scratch, { recursive: true, force: true });
}
