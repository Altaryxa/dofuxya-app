# Modèles de reconnaissance de texte

Modèles PP-OCRv5 de PaddleOCR (PaddlePaddle), au format ONNX publié par RapidOCR, sous licence Apache-2.0
(texte dans `LICENSE-Apache-2.0.txt`). Ils sont inclus dans `Dofuxya.exe` et servent à la lecture d'écran
(`src/PaddleOcr.cs`), exécutés sur le PC par ONNX Runtime (Microsoft, licence MIT). Aucune image n'est envoyée.

- `ch_PP-OCRv5_det_mobile.onnx` : repère les lignes de texte.
  SHA-256 `4d97c44a20d30a81aad087d6a396b08f786c4635742afc391f6621f5c6ae78ae`
- `latin_PP-OCRv5_rec_mobile.onnx` : lit chaque ligne (alphabet latin, dictionnaire rangé dans le modèle).
  SHA-256 `b20bd37c168a570f583afbc8cd7925603890efbcdc000a59e22c269d160b5f5a`

Origine : PaddleOCR (https://github.com/PaddlePaddle/PaddleOCR), conversion ONNX RapidOCR
(https://github.com/RapidAI/RapidOCR) ; copie reprise d'Assistant Forge (SiclUve, MIT).
