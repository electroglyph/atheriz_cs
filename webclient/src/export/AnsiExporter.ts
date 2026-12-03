import { CanvasState } from '../state/CanvasState';
import { buildCompositeAnsiPreview } from './AnsiPreview';
import { encodeDocument, type DocumentContext } from './ansiDocument';

// This sequence is used as a layer boundary marker in .ans files.
// Save-cursor x3 + Restore-cursor x3 is a no-op in any standard terminal,
// but is distinctive enough for our parser to detect.
export const LAYER_BOUNDARY_MARKER = '\x1b[s\x1b[u\x1b[s\x1b[u\x1b[s\x1b[u';

// The terminal plays the correction pass. The editor imports the layers above it.
export const COMPOSITE_PLAYBACK_MARKER = '\x1b[s\x1b[s\x1b[u\x1b[u\x1b[s\x1b[u';

export class AnsiExporter {
    public static export(state: CanvasState, context?: DocumentContext): string {
        const { w, h } = state.serverBounds;
        const picture = buildCompositeAnsiPreview(state, true);
        return `\x1b[8;${h};${w}t\x1b[2J\x1b[H\x1b[0m` + picture + encodeDocument(state, context) + '\x1b[0m';
    }

    public static download(state: CanvasState, filename = 'drawing.ans', context?: DocumentContext) {
        const data = this.export(state, context);
        const blob = new Blob([data], { type: 'text/plain' });
        const url = URL.createObjectURL(blob);

        const a = document.createElement('a');
        a.href = url;
        a.download = filename;
        document.body.appendChild(a);
        a.click();

        setTimeout(() => {
            document.body.removeChild(a);
            URL.revokeObjectURL(url);
        }, 100);
    }
}
