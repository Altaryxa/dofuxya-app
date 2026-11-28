// Catalogue de l'assistant de forgemagie, tiré des données du jeu publiées par ledouxm/dofus-sqlite
// (dernière version du jeu en ligne, hors bêta) : objets forgemageables (lignes min/max), runes (bonus) et
// poids officiels des effets (effectPowerRate). Écrit assets/forge/catalogue.json.gz, inclus dans Dofuxya.exe.
//
// Usage : node outils/catalogue-forge.mjs            (télécharge la dernière publication)
//         node outils/catalogue-forge.mjs <dossier>  (fichiers déjà téléchargés : itemsdata.json, effectsdata.json,
//                                                     itemtypesdata.json, i18n_fr.json)
import { mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { gzipSync } from "node:zlib";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const REPO = "ledouxm/dofus-sqlite";
const OUT = join(dirname(fileURLToPath(import.meta.url)), "..", "assets", "forge", "catalogue.json.gz");

// Types d'objets forgemageables (comme Assistant Forge) : pas de familiers, Dofus, trophées ni montures.
const TYPES = new Map([
  [1, "Amulette"], [9, "Anneau"], [10, "Ceinture"], [11, "Bottes"], [16, "Chapeau"], [17, "Cape"], [82, "Bouclier"],
  [2, "Arc"], [3, "Baguette"], [4, "Bâton"], [5, "Dague"], [6, "Épée"], [7, "Marteau"], [8, "Pelle"], [19, "Hache"],
  [21, "Pioche"], [22, "Faux"], [271, "Lance"], [114, "Arme magique"], [20, "Outil"],
]);
const RUNE_TYPE = 78;

// Les identifiants de référence (« rid ») dépassent la précision des nombres JavaScript : lus comme du texte.
const parse = (json) => JSON.parse(json.replace(/"rid":\s*(-?\d+)/g, '"rid":"$1"'));

async function fetchJson(url) {
  const response = await fetch(url, { headers: { "User-Agent": "dofuxya-catalogue" } });
  if (!response.ok) throw new Error(`${url} : ${response.status}`);
  return parse(await response.text());
}

async function load() {
  const folder = process.argv[2];
  if (folder) {
    const read = (name) => parse(readFileSync(join(folder, name), "utf8"));
    return { tag: "local", items: read("itemsdata.json"), effects: read("effectsdata.json"),
      types: read("itemtypesdata.json"), fr: read("i18n_fr.json") };
  }
  const release = await fetchJson(`https://api.github.com/repos/${REPO}/releases/latest`);
  if (release.prerelease) throw new Error("La dernière publication est une bêta.");
  const asset = (name) => {
    const found = release.assets.find((a) => a.name === name);
    if (!found) throw new Error(`${name} absent de ${release.tag_name}`);
    return fetchJson(found.browser_download_url);
  };
  console.log(`Données du jeu ${release.tag_name} : téléchargement…`);
  const [items, effects, types, fr] = await Promise.all([asset("itemsdata.json"), asset("effectsdata.json"),
    asset("itemtypesdata.json"), asset("i18n_fr.json")]);
  return { tag: release.tag_name, items, effects, types, fr };
}

const { tag, items: itemsFile, effects: effectsFile, fr } = await load();
const text = (id) => (fr[String(id)] ?? "").trim();
const refs = new Map(itemsFile.references.RefIds.map((r) => [r.rid, r.data]));
const rowsOf = (file) => file.references.RefIds.map((r) => r.data).filter((d) => d && d.id !== undefined);

// Libellé d'un effet à partir de sa description (« #1{{~1~2 à }}#2 Vitalité » -> « Vitalité »).
function label(description) {
  return description
    .replace(/\{\{~[a-z]+\}\}/g, "")
    .replace(/#\d\{\{[^}]*\}\}#\d/g, "")
    .replace(/#\d/g, "")
    .replace(/^[-+%]\s*/, "")
    .replace(/\s+/g, " ")
    .trim();
}

const effects = new Map();
for (const e of rowsOf(effectsFile)) {
  const description = text(e.descriptionId);
  effects.set(e.id, {
    name: label(description),
    weight: e.effectPowerRate ?? 0,
    percent: description.includes("#2%") || !!e.isInPercent,
    malus: description.trimStart().startsWith("-"),
    opposite: e.oppositeId ?? -1,
  });
}

const used = new Set();
const lines = (item) =>
  item.possibleEffects.Array.map((p) => refs.get(p.rid)).filter(Boolean).map((d) => {
    used.add(d.actionId);
    return [d.actionId, d.diceNum, d.diceSide > 0 ? d.diceSide : d.diceNum];
  });

const catalogItems = [];
const runes = [];
for (const item of rowsOf(itemsFile)) {
  if (item.nameId === undefined) continue;
  const name = text(item.nameId);
  if (!name) continue;
  if (item.typeId === RUNE_TYPE) {
    const effect = lines(item)[0];
    if (effect) runes.push({ id: item.id, name, icon: item.iconId, effect: effect[0], bonus: effect[1] });
  } else if (TYPES.has(item.typeId) && item.level >= 1 && item.level <= 200) {
    const itemLines = lines(item).filter(([id]) => (effects.get(id)?.weight ?? 0) !== 0);
    if (itemLines.length > 0) {
      catalogItems.push({ id: item.id, name, level: item.level, type: TYPES.get(item.typeId), lines: itemLines });
    }
  }
}
// Effets utiles seulement (lignes des objets, runes, et leur effet opposé : malus).
for (const r of runes) used.add(r.effect);
for (const id of [...used]) {
  const opposite = effects.get(id)?.opposite;
  if (opposite > 0) used.add(opposite);
}
const catalogEffects = {};
for (const id of [...used].sort((a, b) => a - b)) {
  const e = effects.get(id);
  if (e) catalogEffects[id] = e;
}

const catalog = {
  source: `${REPO} ${tag}`,
  generated: new Date().toISOString().slice(0, 10),
  effects: catalogEffects,
  runes: runes.sort((a, b) => a.effect - b.effect || a.bonus - b.bonus),
  items: catalogItems.sort((a, b) => a.name.localeCompare(b.name, "fr")),
};
mkdirSync(dirname(OUT), { recursive: true });
const json = JSON.stringify(catalog);
writeFileSync(OUT, gzipSync(json, { level: 9 }));
console.log(`${catalogItems.length} objets, ${runes.length} runes, ${Object.keys(catalogEffects).length} effets : ` +
  `${(json.length / 1e6).toFixed(1)} Mo, ${(gzipSync(json).length / 1e3).toFixed(0)} ko compressé -> ${OUT}`);
