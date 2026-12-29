$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

# Keep the artwork in vector drawing commands so regenerating the checked-in
# assets only needs PowerShell and Windows, with no image editor or extra SDK.
if (-not ('Calarm.IconArtwork' -as [type])) {
    $taskDrawingReferences = @([Drawing.Bitmap].Assembly.Location, [Drawing.Color].Assembly.Location, [ComponentModel.Component].Assembly.Location)
    $taskDrawingReferences += @(Get-ChildItem -LiteralPath $PSHOME -Filter 'System.Private.Windows.*.dll' | ForEach-Object FullName)
    Add-Type -ReferencedAssemblies ($taskDrawingReferences | Select-Object -Unique) -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace Calarm
{
    public static class IconArtwork
    {
        private static readonly Color Blue = Color.FromArgb(83, 106, 244);

        private static GraphicsPath Rounded(float x, float y, float width, float height, float radius)
        {
            var path = new GraphicsPath();
            float diameter = radius * 2;
            path.AddArc(x, y, diameter, diameter, 180, 90);
            path.AddArc(x + width - diameter, y, diameter, diameter, 270, 90);
            path.AddArc(x + width - diameter, y + height - diameter, diameter, diameter, 0, 90);
            path.AddArc(x, y + height - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void FillRounded(Graphics graphics, Brush brush, float x, float y,
            float width, float height, float radius)
        {
            using (var path = Rounded(x, y, width, height, radius))
                graphics.FillPath(brush, path);
        }

        public static byte[] Render(int size)
        {
            // Supersample each size from the vector artwork, including tiny tray icons.
            const int samples = 4;
            using (var canvas = new Bitmap(size * samples, size * samples, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(canvas))
            {
                graphics.Clear(Color.Transparent);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.ScaleTransform(size * samples / 256f, size * samples / 256f);

                using (var shadow = new SolidBrush(Color.FromArgb(28, 38, 51, 104)))
                    FillRounded(graphics, shadow, 24, 52, 184, 174, 26);

                using (var calendar = Rounded(24, 44, 184, 176, 26))
                using (var header = new LinearGradientBrush(new Rectangle(24, 44, 184, 176),
                    Color.FromArgb(112, 129, 255), Blue, 70f))
                    graphics.FillPath(header, calendar);

                using (var paper = new GraphicsPath())
                using (var fill = new LinearGradientBrush(new Rectangle(24, 100, 184, 120),
                    Color.White, Color.FromArgb(232, 237, 255), 90f))
                using (var edge = new Pen(Blue, 3))
                {
                    paper.AddLine(24, 100, 208, 100);
                    paper.AddLine(208, 100, 208, 194);
                    paper.AddBezier(208, 194, 208, 210, 198, 220, 182, 220);
                    paper.AddLine(182, 220, 50, 220);
                    paper.AddBezier(50, 220, 34, 220, 24, 210, 24, 194);
                    paper.CloseFigure();
                    graphics.FillPath(fill, paper);
                    graphics.DrawPath(edge, paper);
                }

                using (var binding = new SolidBrush(Blue))
                using (var highlight = new SolidBrush(Color.White))
                {
                    FillRounded(graphics, binding, 60, 24, 20, 48, 10);
                    FillRounded(graphics, binding, 148, 24, 20, 48, 10);
                    FillRounded(graphics, highlight, 64, 30, 12, 38, 6);
                    FillRounded(graphics, highlight, 152, 30, 12, 38, 6);
                }

                using (var date = new SolidBrush(Blue))
                {
                    FillRounded(graphics, date, 54, 126, 24, 22, 5);
                    FillRounded(graphics, date, 96, 126, 24, 22, 5);
                    FillRounded(graphics, date, 54, 168, 24, 22, 5);
                    FillRounded(graphics, date, 96, 168, 24, 22, 5);
                }

                using (var outline = new Pen(Blue, 9) { LineJoin = LineJoin.Round })
                using (var clapper = new SolidBrush(Color.FromArgb(239, 158, 37)))
                using (var bell = new GraphicsPath())
                using (var gold = new LinearGradientBrush(new Rectangle(145, 132, 86, 84),
                    Color.FromArgb(255, 220, 116), Color.FromArgb(255, 184, 49), 65f))
                {
                    graphics.FillEllipse(clapper, 176, 208, 24, 26);
                    graphics.DrawEllipse(outline, 176, 208, 24, 26);
                    bell.AddBezier(150, 200, 157, 192, 158, 188, 158, 174);
                    bell.AddBezier(158, 174, 158, 158, 167, 147, 180, 144);
                    bell.AddLine(180, 144, 180, 140);
                    bell.AddBezier(180, 140, 180, 129, 196, 129, 196, 140);
                    bell.AddLine(196, 140, 196, 144);
                    bell.AddBezier(196, 144, 210, 147, 218, 158, 218, 174);
                    bell.AddBezier(218, 174, 218, 188, 219, 192, 226, 200);
                    bell.AddBezier(226, 200, 232, 207, 228, 214, 221, 214);
                    bell.AddLine(221, 214, 155, 214);
                    bell.AddBezier(155, 214, 148, 214, 144, 207, 150, 200);
                    bell.CloseFigure();
                    graphics.DrawPath(outline, bell);
                    graphics.FillPath(gold, bell);
                }

                using (var result = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                using (var output = Graphics.FromImage(result))
                using (var stream = new MemoryStream())
                {
                    output.CompositingMode = CompositingMode.SourceCopy;
                    output.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    output.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    output.DrawImage(canvas, new Rectangle(0, 0, size, size),
                        0, 0, canvas.Width, canvas.Height, GraphicsUnit.Pixel);
                    result.Save(stream, ImageFormat.Png);
                    return stream.ToArray();
                }
            }
        }

        public static void WriteIco(string filename, int[] sizes)
        {
            var frames = new byte[sizes.Length][];
            for (int i = 0; i < sizes.Length; i++) frames[i] = Render(sizes[i]);
            using (var writer = new BinaryWriter(File.Create(filename)))
            {
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
                    writer.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write(frames[i].Length);
                    writer.Write(offset);
                    offset += frames[i].Length;
                }
                foreach (var frame in frames) writer.Write(frame);
            }
        }
    }
}
'@
}

$taskAssets = Join-Path (Split-Path -Parent $PSScriptRoot) 'desktop\Calarm.Windows\Assets'
$taskSizes = @(16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256)
foreach ($taskSize in $taskSizes) {
    $taskPng = [Calarm.IconArtwork]::Render($taskSize)
    foreach ($taskVariant in @('', '_altform-unplated', '_altform-lightunplated')) {
        [IO.File]::WriteAllBytes((Join-Path $taskAssets "Square44x44Logo.targetsize-${taskSize}${taskVariant}.png"), $taskPng)
    }
}

foreach ($taskLogo in @(@('Square44x44Logo', 44), @('Square150x150Logo', 150), @('StoreLogo', 50))) {
    foreach ($taskScale in @(100, 200, 400)) {
        $taskSize = [int]$taskLogo[1] * $taskScale / 100
        $taskSuffix = if ($taskScale -eq 100) { '' } else { ".scale-${taskScale}" }
        [IO.File]::WriteAllBytes((Join-Path $taskAssets "$($taskLogo[0])${taskSuffix}.png"), [Calarm.IconArtwork]::Render($taskSize))
    }
}
[Calarm.IconArtwork]::WriteIco((Join-Path $taskAssets 'Calarm.ico'), [int[]]($taskSizes + 128 | Sort-Object))
Write-Output "Generated calendar and bell icons in $taskAssets"
