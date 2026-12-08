# Catalogue de la forgemagie

`catalogue.json.gz` est fabriqué par `node outils/catalogue-forge.mjs` à partir des fichiers officiels du jeu
(version Dofus 3 en ligne publiée par Ankama, hors bêta ; lecture par `outils/donnees-jeu.mjs`, qui s'appuie sur
`scripts/donnees-jeu` du dépôt Dofuxya rangé à côté) : objets forgemageables de niveau 1 à 200 (lignes
min/max), runes (bonus) et poids officiels d'un point de chaque effet (`effectPowerRate` ; négatif pour un malus).
Il est inclus dans `Dofuxya.exe`. À régénérer quand le jeu change (nouveaux objets).
