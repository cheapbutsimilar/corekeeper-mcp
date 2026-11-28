/** Result of the bridge method `world.tiles`: a row-major grid whose first row is the lowest z. */
export interface TileScan {
  origin: { x: number; z: number };
  width: number;
  height: number;
  types: string[];
  grid: number[];
}

const PREFERRED: Record<string, string> = {
  none: " ",
  ground: ".",
  wall: "#",
  water: "~",
  ore: "*",
  pit: "o",
  bridge: "=",
};

const SPARE = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

/** Picks one character per tile type: a familiar symbol when there is one, otherwise a spare letter. */
export function assignSymbols(types: string[]): string[] {
  const used = new Set<string>(["@"]);
  const symbols: string[] = [];
  let spare = 0;
  for (const type of types) {
    let symbol = PREFERRED[type.toLowerCase()];
    if (symbol === undefined || used.has(symbol)) {
      while (spare < SPARE.length && used.has(SPARE.charAt(spare))) spare++;
      symbol = spare < SPARE.length ? SPARE.charAt(spare) : "?";
    }
    used.add(symbol);
    symbols.push(symbol);
  }
  return symbols;
}

/** Draws the scan as text with north (+z) at the top, the way the game shows it on screen. */
export function renderTileMap(scan: TileScan, player?: { x: number; z: number }): string {
  const symbols = assignSymbols(scan.types);
  const maxX = scan.origin.x + scan.width - 1;
  const maxZ = scan.origin.z + scan.height - 1;
  const labelWidth = Math.max(String(scan.origin.z).length, String(maxZ).length);
  const lines: string[] = [];

  for (let row = scan.height - 1; row >= 0; row--) {
    const z = scan.origin.z + row;
    let line = "";
    for (let column = 0; column < scan.width; column++) {
      const x = scan.origin.x + column;
      if (player && player.x === x && player.z === z) line += "@";
      else line += symbols[scan.grid[row * scan.width + column] ?? -1] ?? "?";
    }
    lines.push(`z=${String(z).padStart(labelWidth)} |${line}|`);
  }

  const legend = scan.types.map((type, index) => `'${symbols[index]}' ${type}`);
  if (player) legend.unshift("'@' player");
  return [
    `Tiles x ${scan.origin.x}..${maxX} (left to right), z ${scan.origin.z}..${maxZ} (bottom to top). North (+z) is up.`,
    ...lines,
    `Legend: ${legend.join(", ")}`,
  ].join("\n");
}
