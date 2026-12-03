import { createHash } from 'node:crypto';
import { lstatSync, readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

const root = process.argv[2];
if (!root || !lstatSync(join(root, 'src'), { throwIfNoEntry: false })?.isDirectory()) {
    throw new Error('Expected a webclient directory containing src');
}

function* collectFiles(relativePath) {
    const path = join(root, relativePath);
    const entry = lstatSync(path, { throwIfNoEntry: false });
    if (entry?.isDirectory()) {
        for (const name of readdirSync(path)) {
            yield* collectFiles(`${relativePath}/${name}`);
        }
    } else if (entry?.isFile()) {
        yield relativePath;
    }
}

const inputs = [
    'src', 'fonts', 'public', 'index.html', 'webclient/index.html',
    'vite.config.ts', 'package.json', 'package-lock.json', 'tsconfig.json',
];
const files = inputs.flatMap((input) => [...collectFiles(input)]).sort();
const hash = createHash('sha256');
for (const file of files) {
    const contents = createHash('sha256').update(readFileSync(join(root, file))).digest('hex');
    hash.update(JSON.stringify([file, contents]));
}
console.log(hash.digest('hex'));
