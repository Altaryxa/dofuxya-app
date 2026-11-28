# Tests de la lecture d'écran

Chaque capture de `captures/` (PNG, fenêtre du jeu) est lue par `Dofuxya.exe --essai-lecture`, et le
résultat est comparé à `attendu.txt` : niveau, oméga, succès débloqués, quêtes terminées.

- Vérifier : `powershell -File tests\verifier-lecture.ps1` (après `build.bat`).
- Chaque zone utile (chat, barre d'XP, fiche, notification) est lue à six tailles (×1 à ×4) et une valeur
  n'est gardée que si deux lectures au moins la donnent, sans lecture contraire ; le résultat liste aussi
  ce qui a été écarté. Le texte lu à chaque taille est écrit à côté du résultat (`….detail.txt`).
- Ajouter une capture : la déposer dans `captures/` (nom parlant : `niveau-200-omega-45.png`,
  `chat-succes.png`…), lancer le script avec `-MettreAJour`, relire `attendu.txt`, puis enregistrer
  les deux.

Le dépôt est public : une capture peut montrer des noms de personnages. La tâche GitHub de
publication lance ces tests avant de fabriquer l'installateur.
