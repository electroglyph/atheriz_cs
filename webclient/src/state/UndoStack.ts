import { CanvasState } from './CanvasState';

interface SelectionHistory {
    getSelectedCells(): Set<string>;
    setSelection(cells: Set<string>): void;
}

type UndoEntry = { id: number; state?: CanvasState; selection?: Set<string> };

export class UndoStack {
    private maxCapacity = 128;
    private undoStack: UndoEntry[] = [];
    private redoStack: UndoEntry[] = [];
    private nextId = 1;
    public lastUndoId: number | undefined;
    public lastRedoId: number | undefined;
    private currentState: CanvasState | null = null;
    
    private listeners: Set<() => void> = new Set();
    private pushListeners: Set<(evictedId?: number) => void> = new Set();

    constructor(private readonly selection?: SelectionHistory) {}

    public setCurrentState(state: CanvasState) {
        this.currentState = state;
    }

    /**
     * Should be called BEFORE a modification happens.
     */
    public push(state: CanvasState) {
        return this.pushEntry(state.snapshot(this.undoStack.at(-1)?.state));
    }

    public pushSelection(): void {
        if (this.selection) this.pushEntry();
    }

    private pushEntry(state?: CanvasState) {
        const id = this.nextId++;
        this.undoStack.push({ id, state, selection: this.selection?.getSelectedCells() });
        const evicted = this.undoStack.length > this.maxCapacity ? this.undoStack.shift() : undefined;
        this.redoStack = []; // Clear redo stack on new action
        this.notify();
        for (const listener of this.pushListeners) listener(evicted?.id);
        return id;
    }

    public canUndo(): boolean {
        return this.undoStack.length > 0;
    }

    public get nextUndoId(): number | undefined {
        return this.undoStack.at(-1)?.id;
    }

    public get depth(): number {
        return this.undoStack.length;
    }

    public canRedo(): boolean {
        return this.redoStack.length > 0;
    }

    public undo(): CanvasState | null {
        if (!this.canUndo() || !this.currentState) return null;
        
        const { id, state, selection } = this.undoStack.pop()!;
        this.redoStack.push({
            id, state: state && this.currentState.snapshot(this.redoStack.at(-1)?.state),
            selection: this.selection?.getSelectedCells(),
        });
        this.lastUndoId = id;
        this.lastRedoId = undefined;
        if (state) this.currentState = state.clone();
        if (selection) this.selection?.setSelection(selection);
        this.notify();
        return this.currentState;
    }

    public redo(): CanvasState | null {
        if (!this.canRedo() || !this.currentState) return null;
        
        const { id, state, selection } = this.redoStack.pop()!;
        this.undoStack.push({
            id, state: state && this.currentState.snapshot(this.undoStack.at(-1)?.state),
            selection: this.selection?.getSelectedCells(),
        });
        this.lastUndoId = undefined;
        this.lastRedoId = id;
        if (state) this.currentState = state.clone();
        if (selection) this.selection?.setSelection(selection);
        this.notify();
        return this.currentState;
    }

    /**
     * Undo back to an earlier checkpoint depth (see {@link depth}), popping
     * every entry pushed after it. Used when an async server rejection must
     * revert its own stroke even if the user painted more strokes since.
     *
     * Range validation: checkpoints outside 0..depth are out of range and
     * return null without touching either stack. undoTo(depth) is a no-op
     * that returns the current state.
     */
    public undoTo(checkpoint: number): CanvasState | null {
        if (!this.currentState) return null;
        if (!Number.isInteger(checkpoint) || checkpoint < 0 || checkpoint > this.undoStack.length) {
            return null;
        }
        let state: CanvasState | null = this.currentState;
        while (this.undoStack.length > checkpoint) {
            const next = this.undo();
            if (!next) break;
            state = next;
        }
        return state;
    }

    public reset() {
        this.undoStack = [];
        this.redoStack = [];
        this.currentState = null;
        this.lastUndoId = undefined;
        this.lastRedoId = undefined;
        this.notify();
    }

    public onChange(listener: () => void) {
        this.listeners.add(listener);
    }

    /** Fired after every push (which also clears the redo stack): lets
     * non-canvas undo journals (e.g. room-exit edits) drop their redo
     * entries in lockstep so stale depths can never false-match. */
    public onPush(listener: (evictedId?: number) => void) {
        this.pushListeners.add(listener);
    }

    private notify() {
        for (const l of this.listeners) {
            l();
        }
    }
}
