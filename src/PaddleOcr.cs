using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace DofuxyaManager
{
    // Reconnaissance de texte PP-OCRv5 (PaddleOCR, modeles ONNX sous licence Apache-2.0, voir assets\ocr) : un
    // modele repere les lignes de texte, un second lit chaque ligne. Tout est local, sur 2 fils de calcul au plus
    // (le jeu garde la main). Sert a la lecture d'ecran (zones utiles) ; --essai-ocr la compare a Windows.
    internal sealed class PaddleOcr : IDisposable
    {
        public class Line
        {
            public string Text;
            public double Score;
            public Rectangle Box;
        }

        private readonly InferenceSession det;
        private readonly InferenceSession rec;
        private readonly string[] characters;   // 0 = blanc (CTC), puis le dictionnaire, puis l'espace

        // Reglages de RapidOCR (valeurs par defaut de PaddleOCR pour la detection DB).
        private const int MaxSide = 2000;
        // Agrandissement avant detection : petit cote porte a au moins MinSide points (736 dans RapidOCR).
        public int MinSide = 480;
        private const float BinaryThreshold = 0.3f, BoxThreshold = 0.5f, Unclip = 1.6f;
        private const int RecHeight = 48;

        // Modeles ranges dans l'exe (ressources ocr.det.onnx et ocr.rec.onnx).
        public static PaddleOcr FromResources()
        {
            return new PaddleOcr(Resource("ocr.det.onnx"), Resource("ocr.rec.onnx"));
        }

        private static byte[] Resource(string name)
        {
            using (Stream stream = typeof(PaddleOcr).Assembly.GetManifestResourceStream(name))
            {
                if (stream == null) throw new FileNotFoundException("modèle absent de l'outil : " + name);
                using (MemoryStream memory = new MemoryStream())
                {
                    stream.CopyTo(memory);
                    return memory.ToArray();
                }
            }
        }

        private PaddleOcr(byte[] detModel, byte[] recModel)
        {
            SessionOptions options = new SessionOptions();
            options.IntraOpNumThreads = Math.Min(2, Environment.ProcessorCount);
            options.InterOpNumThreads = 1;
            det = new InferenceSession(detModel, options);
            rec = new InferenceSession(recModel, options);
            // Le dictionnaire est range dans le modele (cle « character », un caractere par ligne).
            string dictionary;
            if (!rec.ModelMetadata.CustomMetadataMap.TryGetValue("character", out dictionary))
                throw new InvalidOperationException("dictionnaire absent du modele de lecture");
            List<string> list = new List<string> { "" };
            list.AddRange(dictionary.Replace("\r", "").TrimEnd('\n').Split('\n'));
            list.Add(" ");
            if (list.Count != rec.OutputMetadata.First().Value.Dimensions[2])
                throw new InvalidOperationException("dictionnaire et modèle de lecture ne correspondent pas");
            characters = list.ToArray();
            Info = "dictionnaire : " + characters.Length + " (dont blanc et espace), sorties du modèle : "
                + string.Join("x", rec.OutputMetadata.First().Value.Dimensions) + ", fin du dictionnaire : «"
                + string.Join("|", list.GetRange(Math.Max(0, list.Count - 6), Math.Min(6, list.Count))) + "»";
        }

        public readonly string Info;

        public void Dispose()
        {
            det.Dispose();
            rec.Dispose();
        }

        public List<Line> Read(Bitmap image)
        {
            return Read(image, MinSide);
        }

        // minSide : agrandissement avant detection (736 pour un tableau de petits chiffres, 480 pour le chat).
        public List<Line> Read(Bitmap image, int minSide)
        {
            List<Line> lines = new List<Line>();
            foreach (Rectangle box in Detect(image, minSide))
            {
                using (Bitmap crop = image.Clone(box, PixelFormat.Format24bppRgb))
                {
                    double score;
                    string text = Recognize(crop, out score);
                    // Apostrophes typographiques du jeu ramenees a l'apostrophe simple.
                    text = text.Replace('’', '\'').Replace('‘', '\'').Trim();
                    if (text.Length > 0) lines.Add(new Line { Text = text, Score = score, Box = box });
                }
            }
            // Ordre de lecture : de haut en bas, puis de gauche a droite sur une meme rangee.
            lines.Sort(delegate(Line a, Line b)
            {
                double ay = a.Box.Y + a.Box.Height / 2.0, by = b.Box.Y + b.Box.Height / 2.0;
                if (Math.Abs(ay - by) < Math.Min(a.Box.Height, b.Box.Height) * 0.5) return a.Box.X.CompareTo(b.Box.X);
                return ay.CompareTo(by);
            });
            return lines;
        }

        // ---------- Detection (DB) ----------

        private List<Rectangle> Detect(Bitmap image, int minSide)
        {
            double scale = 1;
            int shortSide = Math.Min(image.Width, image.Height), longSide = Math.Max(image.Width, image.Height);
            if (shortSide < minSide) scale = (double)minSide / shortSide;
            if (longSide * scale > MaxSide) scale = (double)MaxSide / longSide;
            int w = Math.Max(32, (int)Math.Round(image.Width * scale / 32) * 32);
            int h = Math.Max(32, (int)Math.Round(image.Height * scale / 32) * 32);

            DenseTensor<float> input = new DenseTensor<float>(new[] { 1, 3, h, w });
            using (Bitmap resized = Resize(image, w, h))
            {
                // Comme PaddleOCR : image BGR, moyenne et ecart type d'ImageNet.
                float[] mean = { 0.485f, 0.456f, 0.406f }, std = { 0.229f, 0.224f, 0.225f };
                byte[] bgr = Pixels(resized);
                int stride = PixelStride(resized);
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * stride + x * 3;
                        for (int c = 0; c < 3; c++) input[0, c, y, x] = (bgr[i + c] / 255f - mean[c]) / std[c];
                    }
                }
            }
            float[] map;
            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> output =
                det.Run(new[] { NamedOnnxValue.CreateFromTensor(det.InputMetadata.Keys.First(), input) }))
            {
                map = output.First().AsTensor<float>().ToArray();
            }

            // Zones connexes au-dessus du seuil ; chacune devient un rectangle (le texte du jeu est horizontal).
            List<Rectangle> boxes = new List<Rectangle>();
            bool[] seen = new bool[w * h];
            int[] stack = new int[w * h];
            double sx = (double)image.Width / w, sy = (double)image.Height / h;
            for (int start = 0; start < map.Length; start++)
            {
                if (seen[start] || map[start] <= BinaryThreshold) continue;
                int top = 0, count = 0, minX = w, minY = h, maxX = 0, maxY = 0;
                double sum = 0;
                stack[top++] = start;
                seen[start] = true;
                while (top > 0)
                {
                    int p = stack[--top];
                    int px = p % w, py = p / w;
                    count++;
                    sum += map[p];
                    if (px < minX) minX = px;
                    if (px > maxX) maxX = px;
                    if (py < minY) minY = py;
                    if (py > maxY) maxY = py;
                    if (px > 0) Push(p - 1, map, seen, stack, ref top);
                    if (px < w - 1) Push(p + 1, map, seen, stack, ref top);
                    if (py > 0) Push(p - w, map, seen, stack, ref top);
                    if (py < h - 1) Push(p + w, map, seen, stack, ref top);
                }
                int bw = maxX - minX + 1, bh = maxY - minY + 1;
                if (Math.Min(bw, bh) < 3 || sum / count < BoxThreshold) continue;
                // Agrandissement de la zone (« unclip ») : d = aire x 1,6 / perimetre.
                double d = bw * bh * Unclip / (2.0 * (bw + bh));
                int x0 = (int)Math.Floor((minX - d) * sx), y0 = (int)Math.Floor((minY - d) * sy);
                int x1 = (int)Math.Ceiling((maxX + 1 + d) * sx), y1 = (int)Math.Ceiling((maxY + 1 + d) * sy);
                Rectangle box = Rectangle.FromLTRB(Math.Max(0, x0), Math.Max(0, y0),
                    Math.Min(image.Width, x1), Math.Min(image.Height, y1));
                if (box.Width >= 4 && box.Height >= 4) boxes.Add(box);
            }
            return boxes;
        }

        private static void Push(int p, float[] map, bool[] seen, int[] stack, ref int top)
        {
            if (seen[p] || map[p] <= BinaryThreshold) return;
            seen[p] = true;
            stack[top++] = p;
        }

        // ---------- Lecture d'une ligne (CTC) ----------

        private string Recognize(Bitmap crop, out double score)
        {
            int w = Math.Max(8, (int)Math.Ceiling(RecHeight * (double)crop.Width / crop.Height / 8) * 8);
            DenseTensor<float> input = new DenseTensor<float>(new[] { 1, 3, RecHeight, w });
            using (Bitmap resized = Resize(crop, w, RecHeight))
            {
                byte[] bgr = Pixels(resized);
                int stride = PixelStride(resized);
                for (int y = 0; y < RecHeight; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * stride + x * 3;
                        for (int c = 0; c < 3; c++) input[0, c, y, x] = (bgr[i + c] / 255f - 0.5f) / 0.5f;
                    }
                }
            }
            StringBuilder text = new StringBuilder();
            double total = 0;
            int kept = 0;
            using (IDisposableReadOnlyCollection<DisposableNamedOnnxValue> output =
                rec.Run(new[] { NamedOnnxValue.CreateFromTensor(rec.InputMetadata.Keys.First(), input) }))
            {
                Tensor<float> probs = output.First().AsTensor<float>();
                int steps = probs.Dimensions[1], classes = probs.Dimensions[2];
                int previous = -1;
                for (int t = 0; t < steps; t++)
                {
                    int best = 0;
                    float bestValue = float.MinValue;
                    for (int c = 0; c < classes; c++)
                    {
                        float v = probs[0, t, c];
                        if (v > bestValue) { bestValue = v; best = c; }
                    }
                    if (best != 0 && best != previous && best < characters.Length)
                    {
                        text.Append(characters[best]);
                        total += bestValue;
                        kept++;
                    }
                    previous = best;
                }
            }
            score = kept > 0 ? total / kept : 0;
            return text.ToString();
        }

        // ---------- Images ----------

        private static Bitmap Resize(Bitmap image, int w, int h)
        {
            Bitmap result = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (Graphics graphics = Graphics.FromImage(result))
            using (ImageAttributes edges = new ImageAttributes())
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                edges.SetWrapMode(WrapMode.TileFlipXY);
                graphics.DrawImage(image, new Rectangle(0, 0, w, h), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, edges);
            }
            return result;
        }

        private static int PixelStride(Bitmap image)
        {
            return (image.Width * 3 + 3) / 4 * 4;
        }

        // Octets B, G, R de chaque point (image 24 bits).
        private static byte[] Pixels(Bitmap image)
        {
            BitmapData data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly,
                PixelFormat.Format24bppRgb);
            byte[] bytes = new byte[data.Stride * image.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            image.UnlockBits(data);
            return bytes;
        }
    }
}
