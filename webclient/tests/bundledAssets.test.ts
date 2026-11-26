import { describe, it, expect } from 'vitest';
import { readFileSync } from 'fs';
import { join } from 'path';

const root = join(__dirname, '..');

describe('bundled terminal font is referenced consistently', () => {
  it('bundled FiraCode.css declares the legacy family the app references', () => {
    const css = readFileSync(join(root, 'fonts/FiraCode.css'), 'utf8');
    expect(css).toMatch(/'Fira Custom'/);
  });

  it('terminal defaults to the bundled legacy family', () => {
    const source = readFileSync(join(root, 'src/webclient/main.ts'), 'utf8');
    expect(source).toContain('"Fira Custom", Menlo, monospace');
  });
});
