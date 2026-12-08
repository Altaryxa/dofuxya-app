// Icônes des runes de forgemagie, tirées des fichiers officiels du jeu (donnees-jeu.mjs) : une image par
// rune du catalogue (assets/forge/catalogue.json.gz), rangée dans assets/forge/runes/<id de la rune>.png et incluse dans
// Dofuxya.exe. Elles servent à reconnaître la rune d'un échec à son icône dans l'historique de l'atelier.
//
// Usage : node outils/icones-runes.mjs   (version officielle du jeu en ligne)
import { copyFileSync, existsSync, mkdirSync, readFileSync, rmSync } from "node:fs";
import { gunzipSync } from "node:zlib";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import { gameImages, officialVersion } from "./donnees-jeu.mjs";

const ROOT = join(dirname(fileURLToPath(import.meta.url)), "..");
const OUT = join(ROOT, "assets", "forge", "runes");
const catalog = JSON.parse(gunzipSync(readFileSync(join(ROOT, "assets", "forge", "catalogue.json.gz"))).toString("utf8"));

const version = await officialVersion();
console.log(`Images des objets (jeu ${version}) : lecture des fichiers officiels…`);
const files = gameImages(version, "images-item.zip", [...new Set(catalog.runes.map((r) => `1x/${r.icon}.png`))]);
try {
  rmSync(OUT, { recursive: true, force: true });
  mkdirSync(OUT, { recursive: true });
  let count = 0;
  for (const rune of catalog.runes) {
    const source = join(files, "1x", `${rune.icon}.png`);
    if (!existsSync(source)) { console.warn("icône absente : " + rune.name); continue; }
    copyFileSync(source, join(OUT, `${rune.id}.png`));
    count++;
  }
  console.log(`${count} icônes de runes sur ${catalog.runes.length} -> ${OUT}`);
} finally {
  rmSync(dirname(files), { recursive: true, force: true });
}
