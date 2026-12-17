import { Color, AppState, GradientPattern } from '../types';
import { cssColor, sampleGradient, colorEquals, isValidColor } from '../utils/colors';
import { gradientPosition } from '../tools/gradient';
import { ColorPickerModal } from './ColorPickerModal';

const patterns: Record<GradientPattern, string> = {
    linear: 'Drag from the first color to the last.',
    radial: 'Start at the center. Drag to set the radius.',
    diamond: 'Drag from the center to a corner of the diamond.',
    reflected: 'Start on the mirror axis. Drag to fade equally on both sides.',
    conic: 'Drag from the center to set the starting ray. Colors sweep clockwise.',
    rings: 'Drag from the center to the first ring. Colors repeat out and back.',
};

export class GradientPicker {
    private appState: AppState;
    private container: HTMLElement;
    private readonly swatches = new Map<GradientPattern, HTMLCanvasElement>();
    private readonly hint = document.createElement('p');
    private previewBar!: HTMLElement;
    private stopsContainer!: HTMLElement;

    constructor(containerId: string, appState: AppState) {
        this.container = document.getElementById(containerId)!;
        this.appState = appState;

        if (!this.appState.gradientStops || this.appState.gradientStops.length < 2) {
            this.appState.gradientStops = [
                [0, 0, 0] as Color,
                [255, 255, 255] as Color,
            ];
        }

        this.render();
        this.updateUI();
    }

    private get stops(): Color[] {
        return this.appState.gradientStops;
    }

    /** Replace the gradient stops (editor-settings restore); ignored unless
     * at least two valid colors are given. */
    public setStops(stops: Color[]) {
        const valid = stops.filter(isValidColor).map((c) => [...c] as Color);
        if (valid.length < 2) return;
        this.appState.gradientStops = valid;
        this.updateUI();
    }

    private render() {
        this.container.innerHTML = '';

        const choices = document.createElement('div');
        choices.className = 'gradient-patterns';
        choices.setAttribute('role', 'group');
        choices.setAttribute('aria-label', 'Gradient pattern');
        for (const pattern of Object.keys(patterns) as GradientPattern[]) {
            const button = document.createElement('button');
            button.type = 'button';
            button.title = patterns[pattern];
            const canvas = document.createElement('canvas');
            canvas.width = 65;
            canvas.height = 33;
            canvas.setAttribute('aria-hidden', 'true');
            this.swatches.set(pattern, canvas);
            button.append(canvas, pattern[0].toUpperCase() + pattern.slice(1));
            button.addEventListener('click', () => {
                this.appState.gradientPattern = pattern;
                this.showPattern();
            });
            choices.append(button);
        }
        this.hint.className = 'gradient-hint';
        this.hint.setAttribute('aria-live', 'polite');
        this.container.append(choices, this.hint);
        this.showPattern();

        this.previewBar = document.createElement('div');
        this.previewBar.className = 'gradient-preview-bar';

        this.stopsContainer = document.createElement('div');
        this.stopsContainer.className = 'gradient-stops-row';

        this.previewBar.addEventListener('click', (e) => {
            this.onBarClick(e);
        });

        this.previewBar.addEventListener('contextmenu', (e) => {
            e.preventDefault();
        });

        this.container.appendChild(this.previewBar);
        this.container.appendChild(this.stopsContainer);
    }

    private showPattern() {
        const current = this.appState.gradientPattern ?? 'linear';
        for (const [pattern, canvas] of this.swatches) {
            canvas.parentElement!.setAttribute('aria-pressed', String(pattern === current));
        }
        this.hint.textContent = patterns[current] + ' Start anywhere, even outside a selection.';
    }

    private drawPatterns() {
        const colors = Array.from({ length: 256 }, (_, i) => cssColor(sampleGradient(this.stops, i / 255)));
        for (const [pattern, canvas] of this.swatches) {
            const ctx = canvas.getContext('2d');
            if (!ctx) continue;
            const start = { x: pattern === 'linear' ? 0 : 32, y: 16 };
            const span = pattern === 'linear' ? 64 : pattern === 'rings' ? 9 : 24;
            const position = gradientPosition(pattern, start, { x: start.x + span, y: start.y });
            for (let y = 0; y < canvas.height; y++) {
                for (let x = 0; x < canvas.width; x++) {
                    ctx.fillStyle = colors[Math.round(position(x, y) * 255)];
                    ctx.fillRect(x, y, 1, 1);
                }
            }
        }
    }

    private updateUI() {
        this.drawPatterns();
        const stops = this.stops;
        const colorStops = stops.map((c: Color, i: number) => {
            const pct = stops.length === 1 ? 0 : (i / (stops.length - 1)) * 100;
            return `${cssColor(c)} ${pct}%`;
        }).join(', ');
        this.previewBar.style.background = `linear-gradient(to right, ${colorStops})`;

        this.stopsContainer.innerHTML = '';
        for (let i = 0; i < stops.length; i++) {
            const marker = document.createElement('div');
            marker.className = 'gradient-stop-marker';
            marker.title = 'Left-click to change color, right-click to remove color';
            if (stops.length <= 2 && (i === 0 || i === stops.length - 1)) {
                marker.classList.add('permanent');
            }
            marker.style.backgroundColor = cssColor(stops[i]);

            const idx = i;
            marker.addEventListener('click', (e) => {
                e.preventDefault();
                e.stopPropagation();
                this.onStopClick(idx);
            });

            marker.addEventListener('contextmenu', (e) => {
                e.preventDefault();
                e.stopPropagation();
                this.onStopRightClick(idx);
            });

            this.stopsContainer.appendChild(marker);
        }
    }

    private onBarClick(e: MouseEvent) {
        const rect = this.previewBar.getBoundingClientRect();
        const x = e.clientX - rect.left;
        // Guard a zero-width bar: x / 0 would be NaN/Infinity and poison
        // the gradient sampling below.
        const t = rect.width <= 0 ? 0 : Math.max(0, Math.min(1, x / rect.width));

        const stops = this.stops;
        const newColor = sampleGradient(stops, t);

        const segment = t * (stops.length - 1);
        const insertIndex = Math.min(Math.floor(segment) + 1, stops.length);

        GradientPicker.getModal().open(newColor).then((result) => {
            if (result) {
                stops.splice(insertIndex, 0, [...result] as Color);
                this.updateUI();
            }
        });
    }

    private onStopClick(index: number) {
        const current = [...this.stops[index]] as Color;
        GradientPicker.getModal().open(current).then((result) => {
            if (result && !colorEquals(result, current)) {
                this.stops[index] = result;
                this.updateUI();
            }
        });
    }

    private onStopRightClick(index: number) {
        const stops = this.stops;
        if (stops.length <= 2) return;

        stops.splice(index, 1);
        this.updateUI();
    }

    private static getModal(): ColorPickerModal {
        return ColorPickerModal.getInstance();
    }
}
