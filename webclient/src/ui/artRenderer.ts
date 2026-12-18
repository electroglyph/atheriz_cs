import type { ChafaConfig } from '../utils/chafaDefaults';

export function addArtRenderer(options: HTMLElement, config: ChafaConfig) {
    const label = document.createElement('label');
    label.style.display = 'block';
    label.style.marginBottom = '0.5rem';
    const select = document.createElement('select');
    select.add(new Option('Chafa', 'chafa'));
    select.add(new Option('AniTerm CPU', 'full'));
    select.add(new Option('AniTerm CPU (blocks only)', 'blocks'));
    label.append('Renderer ', select);
    options.before(label);
    const note = document.createElement('small');
    note.textContent = 'AniTerm supports up to 65,536 cells. Choose blocks only if your font lacks mosaic glyphs.';
    note.hidden = true;
    options.after(note);
    select.addEventListener('change', () => {
        const tier = select.value;
        if (tier === 'full' || tier === 'blocks') config.aniTerm = tier;
        else delete config.aniTerm;
        options.style.display = config.aniTerm ? 'none' : 'grid';
        note.hidden = !config.aniTerm;
    });
}
