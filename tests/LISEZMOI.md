# Tests de la lecture d'écran

Chaque capture de `captures/` (PNG, fenêtre du jeu) est lue par `Dofuxya.exe --essai-lecture`, et le
résultat est comparé à `attendu.txt` : niveau, oméga, succès débloqués, quêtes terminées.

- Vérifier : `powershell -File tests\verifier-lecture.ps1` (après `build.bat`).
- La reconnaissance de Windows repère les zones utiles (chat, barre d'XP, fiche, notification) ; PP-OCRv5
  les lit (lectures peu sûres écartées). Le résultat liste aussi ce qui a été écarté, et le texte lu dans
  chaque zone est écrit à côté du résultat (`….detail.txt`).
- Comparer les deux moteurs sur des zones précises : `Dofuxya.exe --essai-ocr sortie.txt image.png@x,y,l,h …`.
- Forgemagie : `Dofuxya.exe --essai-forge sortie.txt capture1.png capture2.png …` lit l'atelier de chaque capture
  (lignes, reliquat, historique, objet reconnu), enchaîne les captures comme une session (passes déduites) et donne
  le conseil ; les cadres sont dessinés sur une copie de chaque capture (`sortie-1.png`…).
- Fenêtre transparente : `Dofuxya.exe --essai-surcouche sortie.png capture.png` affiche la capture en plein écran à la
  place du jeu, pose la fenêtre de l'assistant dessus et photographie l'écran (3 secondes).
- Ajouter une capture : la déposer dans `captures/` (nom parlant : `niveau-200-omega-45.png`,
  `chat-succes.png`…), lancer le script avec `-MettreAJour`, relire `attendu.txt`, puis enregistrer
  les deux.

Le dépôt est public : une capture peut montrer des noms de personnages. La tâche GitHub de
publication lance ces tests avant de fabriquer l'installateur.
