// Module worker. Probe i8x16.splat and load only the supported artifact.
const simd = WebAssembly.validate(Uint8Array.of(
  0,97,115,109,1,0,0,0, 1,5,1,96,0,1,123, 3,2,1,0,
  10,8,1,6,0,65,0,253,15,11
));
const ready = import(`./${simd ? "simd" : "scalar"}/aniterm.js`).then(async api => {
  await api.default();
  return api;
});
let converter;
self.onmessage = async ({data}) => {
  try {
    const api = await ready;
    if (data.model) {
      const next = new api.Converter(new Uint8Array(data.model), data.tier);
      converter?.free();
      converter = next;
      self.postMessage({ready: true, simd});
      return;
    }
    if (!converter) throw new Error("Load the checkpoint first");
    const {pixels, width, height, cols, rows, matte, format = "rgba"} = data;
    const grid = converter.convertRgba(new Uint8Array(pixels), width, height, cols, rows, matte);
    try {
      const result = {cols: grid.cols, rows: grid.rows};
      if (format === "ansi") {
        self.postMessage({...result, ansi: grid.toAnsi()});
      } else if (format === "rgba") {
        const rgba = grid.toRgba();
        self.postMessage({...result, rgba}, [rgba.buffer]);
      } else {
        throw new Error("Expected rgba or ansi");
      }
    } finally {
      grid.free();
    }
  } catch (error) {
    self.postMessage({error: String(error)});
  }
};
