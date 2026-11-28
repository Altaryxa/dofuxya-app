// Icônes des runes de forgemagie, tirées des données du jeu (images-item.zip de ledouxm/dofus-sqlite) : une image par
// rune du catalogue (assets/forge/catalogue.json.gz), rangée dans assets/forge/runes/<id de la rune>.png et incluse dans
// Dofuxya.exe. Elles servent à reconnaître la rune d'un échec à son icône dans l'historique de l'atelier.
//
// Usage : node outils/icones-runes.mjs              (télécharge la dernière publication, ~235 Mo)
//         node outils/icones-runes.mjs <images.zip> (archive déjà téléchargée)
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { gunzipSync } from "node:zlib";
import { execFileSync } from "node:child_process";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const ROOT = join(dirname(fileURLToPath(import.meta.url)), "..");
const OUT = join(ROOT, "assets", "forge", "runes");
const catalog = JSON.parse(gunzipSync(readFileSync(join(ROOT, "assets", "forge", "catalogue.json.gz"))).toString("utf8"));

const work = mkdtempSync(join(tmpdir(), "dofuxya-runes-"));
try {
  let zip = process.argv[2];
  if (!zip) {
    const release = await (await fetch("https://api.github.com/repos/ledouxm/dofus-sqlite/releases/latest",
      { headers: { "User-Agent": "dofuxya-catalogue" } })).json();
    const asset = release.assets.find((a) => a.name === "images-item.zip");
    if (!asset) throw new Error("images-item.zip absent de la publication " + release.tag_name);
    console.log("Images des objets " + release.tag_name + " : téléchargement…");
    zip = join(work, "images.zip");
    writeFileSync(zip, Buffer.from(await (await fetch(asset.browser_download_url, { redirect: "follow" })).arrayBuffer()));
  }
  const wanted = [...new Set(catalog.runes.map((r) => `1x/${r.icon}.png`))];
  // « tar » de Windows (bsdtar) lit les .zip ; ailleurs, « unzip ».
  const files = join(work, "files");
  mkdirSync(files, { recursive: true });
  if (process.platform === "win32") {
    execFileSync(join(process.env.SystemRoot || "C:\\Windows", "System32", "tar.exe"), ["-xf", zip, "-C", files, ...wanted], { stdio: "ignore" });
  } else {
    execFileSync("unzip", ["-q", "-o", zip, ...wanted, "-d", files], { stdio: "ignore" });
  }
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
  rmSync(work, { recursive: true, force: true });
}
