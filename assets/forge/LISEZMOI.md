# Catalogue de la forgemagie

`catalogue.json.gz` est fabriqué par `node outils/catalogue-forge.mjs` à partir des données du jeu publiées par
ledouxm/dofus-sqlite (dernière version du jeu en ligne, hors bêta) : objets forgemageables de niveau 1 à 200 (lignes
min/max), runes (bonus) et poids officiels d'un point de chaque effet (`effectPowerRate` ; négatif pour un malus).
Il est inclus dans `Dofuxya.exe`. À régénérer quand le jeu change (nouveaux objets).
