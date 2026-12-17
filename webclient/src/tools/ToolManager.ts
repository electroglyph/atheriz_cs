import { Tool, ToolContext } from './Tool';
import { Point } from '../types';
import { BrushTool } from './BrushTool';
import { EraserTool } from './EraserTool';

export class ToolManager {
    private tools: Record<string, Tool> = {};
    private context: ToolContext;
    // Unknown tool ids warn once each instead of failing silently, so a
    // miswired toolbar button is visible in the console without spamming it.
    private warnedUnknownTools: Set<string> = new Set();

    constructor(context: ToolContext) {
        this.context = context;
        
        // Register standard tools
        this.tools['brush'] = new BrushTool();
        this.tools['erase'] = new EraserTool();
        // Rect and Oval to be registered via addTool
    }

    public addTool(id: string, tool: Tool) {
        this.tools[id] = tool;
    }

    public updateModifiers(shift: boolean, alt: boolean, ctrl: boolean) {
        this.context.modifiers.shiftKey = shift;
        this.context.modifiers.altKey = alt;
        this.context.modifiers.ctrlKey = ctrl;
        
        // Let the active tool know state changed without pointer move, 
        // to update hover/drag previews immediately for shift/alt.
        // Usually we'd trigger a re-render here, but mousemove handles it.
    }

    private getActiveTool(): Tool | null {
        const id = this.context.appState.activeToolId;
        const tool = this.tools[id];
        if (!tool) {
            if (!this.warnedUnknownTools.has(id)) {
                this.warnedUnknownTools.add(id);
                console.warn(`ToolManager: unknown tool id "${id}" — ignoring input.`);
            }
            return null;
        }
        return tool;
    }

    public onMouseDown(cell: Point) {
        this.getActiveTool()?.onMouseDown(this.context, cell);
    }

    public get brushActive(): boolean {
        return this.context.appState.activeToolId === 'brush';
    }

    public onDrag(from: Point, to: Point) {
        this.getActiveTool()?.onDrag(this.context, from, to);
    }

    public onMouseUp(cell: Point) {
        this.getActiveTool()?.onMouseUp(this.context, cell);
    }

    public onHover(cell: Point) {
        this.getActiveTool()?.onHover(this.context, cell);
    }

    public onMouseLeave() {
        this.getActiveTool()?.onMouseLeave(this.context);
    }

    public onKeyDown(key: string): boolean {
        // The selection and its clipboard survive tool changes.
        const tool = key === 'ctrl+c' || key === 'ctrl+v' ? this.tools.select : this.getActiveTool();
        if (tool?.onKeyDown) {
            return tool.onKeyDown(this.context, key);
        }
        return false;
    }
}
