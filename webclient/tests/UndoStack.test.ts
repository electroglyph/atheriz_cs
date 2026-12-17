import { describe, it, expect, vi } from 'vitest';
import { UndoStack } from '../src/state/UndoStack';
import { CanvasState } from '../src/state/CanvasState';

describe('UndoStack', () => {
    it('isolates edits to restored rows from earlier undo and later redo entries', () => {
        const stack = new UndoStack();
        const state = new CanvasState(2, 2);
        stack.setCurrentState(state);
        state.setCell(1, 1, { char: 'X', fg: [1, 2, 3], bg: [4, 5, 6], overlay: { char: '+', fg: [7, 8, 9] } });
        const original = state.clone().getCell(1, 1);
        for (let i = 0; i < 3; i++) {
            stack.push(state);
            state.addPasteLayer();
        }
        const restored = stack.undo()!;
        restored.layers[0].cells[1][1].fg[0] = 40;
        expect(stack.undo()!.layers[0].cells[1][1]).toEqual(original);
        const first = stack.undo()!;
        expect(first.getCell(1, 1)).toEqual(original);
        const second = stack.redo()!;
        second.layers[0].cells[1][1].overlay!.fg[1] = 50;
        expect(stack.redo()!.layers[0].cells[1][1].overlay).toEqual(original!.overlay);
        expect(stack.redo()!.layers[0].cells[1][1]).toEqual(original);
    });

    it('manages undo and redo correctly by returning the clone to the caller', () => {
        const stack = new UndoStack();
        const notifySpy = vi.fn();
        stack.onChange(notifySpy);

        // Intial state
        let currentState = new CanvasState(5, 5);
        stack.setCurrentState(currentState);

        // Before modification, we push to undo
        stack.push(currentState);
        
        // Modify
        currentState.setCell(0, 0, { char: 'A', fg: [255,255,255], bg: [0,0,0] });
        
        expect(stack.canUndo()).toBe(true);
        expect(stack.canRedo()).toBe(false);

        // Perform Undo
        const restoredState = stack.undo();
        
        expect(notifySpy).toHaveBeenCalled();
        expect(restoredState).toBeDefined();
        // The restored state should not have the 'A'
        expect(restoredState!.getCell(0, 0)?.char).toBe('');

        // Apply it back as the current simulation
        currentState = restoredState!;

        expect(stack.canUndo()).toBe(false);
        expect(stack.canRedo()).toBe(true);

        // Perform Redo
        const redoneState = stack.redo();
        expect(redoneState).toBeDefined();
        // The redone state should have the 'A' again
        expect(redoneState!.getCell(0, 0)?.char).toBe('A');
    });
});
