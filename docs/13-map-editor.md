# Map editor

> Draw map art, create and wire rooms, get the result onto the live map.

## 1. Opening the editor

Builders open the editor from inside the game with the `mapedit`
command. The server answers `Opening AtheriZ Draw in a new tab.` and
opens the drawing editor in a new tab (canonical client path `/static/atheriz_draw/`; the server also serves `/atheriz_draw`) carrying a one-time grant (a server
key plus the map payload: area, z, grid, rooms, legend, and player
symbol, plus saved editor settings). The browser copy of the grant
expires after 60 seconds, so an idle tab opened a minute later starts a
plain drawing canvas instead of your map session — the server grant
itself is session-bound, not time-bound (it lives while the owning
session is open and only the chain cap evicts it). Launching twice
within a second is throttled
(`Draw launch throttled; ...`) — the newest grant is kept, so wait a
moment and run `mapedit` again. If the browser blocks the popup, the
terminal client shows a fallback banner with an
`Open AtheriZ Draw in a new tab` link (self-dismissing after 10
seconds): allow popups for the game address and retry.

Without a grant the editor still works as a drawing canvas, but every
map operation refuses with `No map edit session — re-run mapedit
in-game.` Nothing is lost by this: artwork is local until you save it to
the server (§6).

## 2. The canvas model and the violet line

The canvas is an infinite black viewport with one rectangle drawn over
it: the **violet outline**, also called the server grid. The rule is one
sentence — **only cells inside the violet outline go to the server**.
Save to server writes that rectangle. Preview and terminal playback display it. The embedded editor document also preserves the surrounding canvas. Cells outside the outline are scratch space:
useful for staging artwork, invisible to the game.

The outline moves itself so you rarely manage it by hand:

- Drawing, moving, rotating, filling, or typing past the outline grows
  the viewport instead of clipping, and the grid expands to include the
  new content.
- Rooms force coverage: whenever the room list changes, the grid grows
  until every known room sits inside it, so room glyphs never fall
  outside the saved rect.
- Flood fill and gradient recolor stay inside the outline; a fill seed
  outside it grows the grid first.

The classic mistake is drawing a beautiful border two cells past the
outline and wondering why the game never shows it. If the outline does
not enclose it, the server never receives it — draw past the line and
let the grid follow, then save.

## 3. Drawing tools

Choose a drawing tool in the top toolbar. Its options appear directly below it. For a fixed rotation or flip, choose the transform and press **Apply transform**.

| Job | Tool |
|---|---|
| Paint single cells (cobbles, walls, grass) | Brush |
| Paint colored glyphs over terrain | Overlay, then paint the same cells |
| Straight runs: a road stretching off the square | Line |
| Boxes and round features: plinths, wells, ponds | Rectangle, Oval |
| Flood an area with one terrain cell | Fill |
| Free color transitions | Gradient |
| Corrections and restyling | Eraser, Eyedropper, Move, Rotate, Type |
| Stamp labels such as `Town Square` | Text (renders a font to cells) |
| Rearrange finished art | Select (rectangle, lasso, magic, color-match, color-fuzzy, single) |

Rounded, double, and heavy lines follow slopes with connected steps in the selected style. Light and custom lines also support **Diagonal** for direct diagonal steps.

Turn on **Overlay** in the tool options row to paint over existing tiles. Overlay glyphs use the selected font and stay within the underlying cell. They survive map saves and cropped exports. ANSI export shows the composite and retains the full editable document for reimport. The character picker can show Kreative Square's glyphs, including its private-use symbols.

To duplicate selected tiles, press **Ctrl+C**, choose **Move**, and drag the selection. Dropping creates a new layer and selects the copy. Drag again to reposition it. **Ctrl+V** places the copy on a new layer at its original coordinates and activates **Move** so you can drag it immediately. Copy takes tiles from the active layer, including colors, styles and overlays. Where that layer is empty, it picks up visible artwork from other layers. Rooms stay in place.

Choose **Flatten all** below **Add Layer** to combine the whole stack into one layer. If any layers are hidden, the editor asks before including them. Press **Ctrl+Z** once to restore the separate layers.

Undo and Redo sit beside the drawing tools (`Ctrl+Z` / `Ctrl+Shift+Z`). Selection changes have their own undo steps. After Escape clears a selection, Ctrl+Z restores the selected tiles and Ctrl+Shift+Z clears them again. Changing the active layer or toggling layer visibility also takes one step. Use the bottom bar for zoom and display font. The left sidebar previews your selected glyph and colors above the palette. Click a swatch to change its color. The gradient stops appear when using Gradient or a gradient fill. Layers (right
sidebar) keep terrain on one layer and labels/props on another so a
repaint never wipes the square's name. Settings round-trip: the editor
restores your last save (active tool, colors, map source) when you
reopen it — editor preferences, not game data, which the server saves on
checkpoint (→ [Saves and backups](10-persistence-saves.md)).

## 4. Rooms: overlay, selection, and the Room panel

Known rooms draw as a colored overlay on their squares. Clear **Room outlines** in the bottom bar to hide the overlay. The adjacent swatch changes its color. The room highlight is a visual guide. Painted cell overlays from §3 are saved with the artwork.

Select squares with the Select tool and the right sidebar follows:

- Exactly one room selected: the **Room** panel shows its `Name` and
  `Description` (plain-text inputs with foreground/background swatches
  and a live preview of how each field looks with its colors) plus its
  `Exits (n)` list.
- Anything else selected: the panel shows `Select a single room to edit
  it.`

The panel's **Save** button writes that room's name, description, and
exits to the server. Feedback lands under the button: `Saved to server.`
on ack, `Denied: <reason>` on refusal (a dialog repeats the reason).
Exits edit in place: `+` adds a blank exit, which must be named and given
a target before it can save (`Blank exit added — name it and set its
target.`). Retargeting an exit arms picking mode
(`Click a room for the exit to lead to…`) — the next room square clicked
becomes the exit's destination. Every exit edit applies optimistically
and rolls back to the pre-save list if the server denies it, so the
panel never shows exits the server refused.

## 5. Create Rooms and Delete Rooms

Two toolbar buttons appear only when they apply, driven by the current
selection:

- **Create rooms** shows when the selection is non-empty and every
  selected square is fresh (no pre-existing rooms). It turns each
  selected square into a room and links fresh rooms to every orthogonal
  neighbor — fresh or pre-existing — with reciprocal cardinal exits
  (the editor composes the exits, including keeping hand-built names
  and skipping already-linked targets; the server applies the payload
  as sent). New rooms land optimistically and the selection
  clears; the server ack confirms (`Saved to server.`, fresh rooms gain
  their default description), while a deny removes the planned rooms,
  restores touched neighbors, and reports the reason. Undo/redo cover
  the whole batch.
- **Delete rooms** shows when at least one selected square is a
  known room; empty squares in the selection are ignored, not deleted.
  Each deleted room's occupants evacuate to the per-room fallback the
  client sends (rooms without a usable fallback are denied instead of
  stranding anyone), and surviving rooms' exits into deleted rooms are
  stripped automatically (mirrored locally). A deny puts everything
  back: rooms, exit lists, and undo state.

Batch limits are server-enforced (up to 256 rooms per create/delete);
oversized or invalid batches are refused whole — nothing partial is
ever written.

## 6. Save to server, export, preview

The **Save to server** button at the top right writes the drawn
cells inside the violet outline to the game map (area and coordinates
from the launch grant). Export/validation failures name the offending
cells — unknown symbols, entries missing colors — and nothing partial
writes: fix the flagged cells and save again.

- **File → Export ANSI** downloads one `.ans` file. A terminal displays the violet-grid artwork. The editor also stores the full canvas (including scratch cells and hidden layers), map coordinates, rooms, exits, legend, and saved editor settings in the file.
- **File → Load ANSI** imports the drawing into the map opened by `mapedit`. **Save to server** writes the artwork to that map. Its rooms, exits, and legend stay attached to the live map. In a standalone editor, Load ANSI restores the full local snapshot, including its rooms and legend. Plain ANSI artwork and earlier layered exports also load.
- **Preview** renders exactly what the server gets (violet grid
  only) in a terminal preview.

The editor edits the same legend the game renders
(→ [World and maps](04-world-maps.md)): **Edit legend** binds cells
to legend entries (symbol plus color), so a cobble cell here becomes a
cobble on every player's `map`. Name entries for players (`cobble`,
`road`, `door`), not for the drawing — the names surface in map output.

## 7. Worked example: draw a room and put it on the map

Goal: draw Town Square cobbles, export the drawing to the game map, and
see it on `map` in the terminal client.

1. Confirm the game enables maps (`MapEnabled` gates client listener/frame registration, → [World and maps](04-world-maps.md); `LegendEnabled` has no engine gate): a
   drawing saved into a game with maps off has nowhere to render. Pick
   the target area now, not after the artwork is done — an export aimed
   at the wrong area writes good cells to the wrong place, which reads
   as map corruption until you compare coordinates.
2. Run `mapedit` and draw the square (§3): brush for cobbles, line for
   the road running off, text for the `Town Square` label on its own
   layer. Check the violet outline encloses all of it (§2).
3. Bind cells in the legend dialog (§6) and press **Save to server**.
   Fix any flagged cells and save again.
4. Select fresh squares beyond the square and press **Create Rooms** to
   extend the neighborhood (§5); wire exits in the Room panel (§4).

Verify in the terminal client (`map` is a per-player toggle, not a
render — → [World and maps](04-world-maps.md)):

```bash
> map
Map enabled.
> look
(town,0,0,0)
A cobbled square with a dry fountain at its center.
Exits: north
You see: torch
```

Editor or in-game commands? Both edit the same map. Draw in the editor when the work is visual (terrain masses, road curves, districts that read as pictures); type the in-game build commands when the work is structural (rooms, exits, descriptions, legend entries one by one — → [World and maps](04-world-maps.md)). When drawing and room disagree (a wall cell across an exit), fix the drawing and save again — export overwrites.

---
Next: [Engine internals](14-engine-internals.md)
