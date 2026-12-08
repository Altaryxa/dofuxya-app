// Données du jeu pour les outils du Manager, tirées des fichiers officiels de Dofus 3 (CDN d'Ankama, celui du
// launcher). La lecture est celle du site : scripts/donnees-jeu/donnees_jeu.py du dépôt Dofuxya, rangé à côté de
// celui-ci (autre emplacement : variable DONNEES_JEU_PY). Prérequis : Python 3.11+ et
// `pip install -r <Dofuxya>/scripts/donnees-jeu/requirements.txt` (interpréteur : variable PYTHON, sinon python).
// Les fichiers téléchargés sont gardés dans le dossier .donnees-jeu/ du dépôt Dofuxya (DONNEES_JEU_DIR).
import { execFileSync } from "node:child_process";
import { existsSync, mkdtempSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const SCRIPT = process.env.DONNEES_JEU_PY
  ?? join(dirname(fileURLToPath(import.meta.url)), "..", "..", "Dofuxya", "scripts", "donnees-jeu", "donnees_jeu.py");
const PYTHON = process.env.PYTHON ?? (process.platform === "win32" ? "python" : "python3");

function python(args) {
  if (!existsSync(SCRIPT)) throw new Error(`Lecture des données du jeu introuvable : ${SCRIPT} (variable DONNEES_JEU_PY)`);
  return execFileSync(PYTHON, [SCRIPT, ...args], {
    encoding: "utf8",
    stdio: ["ignore", "pipe", "inherit"],
    env: { ...process.env, PYTHONIOENCODING: "utf-8" },
  }).trim();
}

// Version officielle de Dofus 3 publiée par Ankama (hors bêta), ex. « 3.8.2.5 ».
export async function officialVersion() {
  return python(["version"]);
}

// Dossier des tables demandées (<nom>data.json, forme brute du jeu) et des textes français (i18n_fr.json).
export function gameTables(version, tables) {
  return python(["tables", version, ...tables, "i18n_fr"]);
}

// Dossier temporaire avec les images voulues d'une archive (« images-item.zip » : chemins « 1x/<id>.png »).
export function gameImages(version, archive, wanted) {
  const work = mkdtempSync(join(tmpdir(), "dofuxya-images-"));
  const list = join(work, "liste.txt");
  writeFileSync(list, wanted.join("\n"));
  const out = join(work, "images");
  python(["images", version, archive, out, list]);
  return out;
}
