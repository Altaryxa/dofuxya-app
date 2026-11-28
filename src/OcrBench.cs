using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;

namespace DofuxyaManager
{
    // Essai : compare la reconnaissance de Windows (x1, x2, x3) et PP-OCRv5 sur les memes zones d'image.
    // « Dofuxya.exe --essai-ocr sortie.txt image.png[@x,y,largeur,hauteur] … »
    internal static class OcrBench
    {
        public static void Run(string[] args)
        {
            StringBuilder report = new StringBuilder();
            Stopwatch clock = Stopwatch.StartNew();
            using (PaddleOcr paddle = PaddleOcr.FromResources())
            {
                report.AppendLine("PP-OCRv5 chargé en " + clock.ElapsedMilliseconds + " ms ; " + paddle.Info);
                for (int i = 2; i < args.Length; i++)
                {
                    string path = args[i];
                    Rectangle area = Rectangle.Empty;
                    int at = path.LastIndexOf('@');
                    if (at > 2)
                    {
                        string[] parts = path.Substring(at + 1).Split(',');
                        area = new Rectangle(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
                        path = path.Substring(0, at);
                    }
                    using (Bitmap source = new Bitmap(path))
                    {
                        if (area.IsEmpty) area = new Rectangle(0, 0, source.Width, source.Height);
                        using (Bitmap image = source.Clone(area, PixelFormat.Format32bppArgb))
                        {
                            report.AppendLine();
                            report.AppendLine("=== " + Path.GetFileName(path) + " @" + area.X + "," + area.Y + "," + area.Width + "," + area.Height);
                            foreach (double scale in new[] { 1.0, 2.0, 3.0 })
                            {
                                clock.Restart();
                                List<string> lines = ScreenReader.RawLines(image, scale);
                                report.AppendLine("--- Windows x" + scale + " (" + clock.ElapsedMilliseconds + " ms)");
                                foreach (string line in lines) report.AppendLine(line);
                            }
                            paddle.Read(image);   // premiere lecture (mise en route) non comptee
                            foreach (int side in new[] { 736, 480, 320 })
                            {
                                paddle.MinSide = side;
                                clock.Restart();
                                List<PaddleOcr.Line> found = paddle.Read(image);
                                report.AppendLine("--- PP-OCRv5 " + side + " (" + clock.ElapsedMilliseconds + " ms)");
                                foreach (PaddleOcr.Line line in found)
                                {
                                    report.AppendLine(string.Format("[{0,4},{1,4}] {2}   ({3:0.00})", line.Box.X, line.Box.Y, line.Text, line.Score));
                                }
                            }
                        }
                    }
                }
            }
            File.WriteAllText(args[1], report.ToString(), Encoding.UTF8);
        }
    }
}
