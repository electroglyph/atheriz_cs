This is just a little unicode drawing app which will become the basis for my map designer in [AtheriZ](https://github.com/electroglyph/atheriz)

diagonal line drawing is a bit janky, but i can't be arsed to fix it right now

probably still a few other bugs to work out

`npm run build` to build, and `npm run dev` to run it locally.

The build includes the drawing editor at `dist/index.html` and the game terminal at `dist/webclient/index.html`.

Run `npm ci`, `npm run dev`, and `npm run build` from `webclient/`. From the repository root, use the built server to stage the client into a game's web directory. The deploy command checks whether it needs to rebuild the bundle.

`dotnet src/Atheriz.Server/bin/Release/net11.0/Atheriz.Server.dll deploy game --web-root /path/to/game/web`

Pass `--no-clean` to keep files the stage would otherwise remove. See the [terminal guide](../docs/12-webclient.md) and [map editor guide](../docs/13-map-editor.md).

## xterm.js

Install Git and use `npm ci` to set up the webclient. Installation and the webclient build, dev, and test commands check the latest commit on the [xterm.js overlay branch](https://github.com/electroglyph/xterm.js/tree/overlay). The browser terminal, headless terminal, and four add-ons are built together from that commit and reused until the branch changes. These commands need network access to check the branch.

To test a local overlay commit before pushing, set `XTERM_OVERLAY_SOURCE` to the absolute path of your xterm.js checkout for the install, build and test commands. The sync script reads the committed `overlay` branch. Unset the variable to resume tracking GitHub.

## Image and font art renderers

The image and text tools use the prebuilt npm archive in `vendor/`. It was packed from the `chafa-wasm` update branch with Chafa 1.18.3. To update it, build WebAssembly and the TypeScript declarations in `chafa-wasm`, run `npm pack`, and install the new archive from `vendor/` to refresh the dependency and lockfile.

AniTerm CPU is available for both tools. The module worker, SIMD and scalar WebAssembly builds, MIT license and GlyphNet v3.2 model live in `public/assets/aniterm-v32-1/`. To update them, copy the worker and both variants of `aniterm.js` and `aniterm_bg.wasm` from the aniterm-cpu web build. Copy `aniterm_v32.safetensors` as `aniterm_v32.bin` for static file serving. The browser loads these assets only when converting with AniTerm.

## Changelog

See [CHANGELOG.md](CHANGELOG.md) for release notes.

## Google Fonts

The Text tool bundles 50 featured fonts (top 10 per Google category) under
`public/gfonts/`, so they work offline and appear directly in the font
dropdown. The full catalogue (~1,950 families, listed in
`src/data/googleFonts.ts`) is browsed via the `G Fonts` button and streams
from `fonts.googleapis.com` on demand — that path needs network access.

`node scripts/fetch_google_fonts.cjs` refreshes the full catalogue
(`src/data/googleFonts.ts`). The 50 bundled families are frozen in
`src/data/featuredGoogleFonts.ts` — edit by hand only, then
`node scripts/cache_google_fonts.cjs --full --featured` downloads any
missing featured files and pruning to the featured set keeps
`public/gfonts/` small.

note: this is almost entirely AI generated code, though i've attempted to do it sanely
