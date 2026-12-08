using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BricsAI.Plugins.V19Tools
{
    /// <summary>
    ///     "Crop to area": erases every model-space entity that lies completely OUTSIDE a closed polygon drawn by the
    ///     user on a crop layer (default "CropArea"). Entities inside OR crossing the boundary are kept whole (no trimming).
    ///     The polygon may be rotated (any closed polyline). Locked/frozen layers are untouched (ERASE skips them).
    ///     Dry run (default) only counts; APPLY erases. Explicit user action — the explode "never delete" rule is not involved.
    /// </summary>
    internal static class CropAreaHelper
    {
        internal const string DefaultLayer = "CropArea";

        internal static string Run(dynamic doc, string layer, bool apply)
        {
            if (string.IsNullOrWhiteSpace(layer)) layer = DefaultLayer;
            string safeLayer = layer.Replace("\"", "");
            try
            {
                var selectionSets = doc.SelectionSets;

                // 1. Find the crop polygon: the closed polyline with the largest bounding box on the layer.
                dynamic ssCrop = NewSet(selectionSets, "BA_CropPoly");
                ssCrop.Select(5, Type.Missing, Type.Missing, new short[] { 8 }, new object[] { safeLayer });
                List<double[]>? best = null;
                double bestArea = -1;
                int candidates = 0;
                for (int i = 0; i < ssCrop.Count; i++)
                {
                    try
                    {
                        dynamic e = ssCrop.Item(i);
                        string kind = (string)e.ObjectName;
                        if (!kind.Equals("AcDbPolyline", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!(bool)e.Closed) continue;
                        double[] c = (double[])e.Coordinates;
                        if (c.Length < 6) continue;
                        var pts = new List<double[]>();
                        for (int k = 0; k + 1 < c.Length; k += 2) pts.Add(new[] { c[k], c[k + 1] });
                        candidates++;
                        double a = Math.Abs(ShoelaceArea(pts));
                        if (a > bestArea) { bestArea = a; best = pts; }
                    }
                    catch { }
                }
                try { ssCrop.Delete(); } catch { }
                if (best == null)
                    return $"Error: no closed polyline found on layer '{safeLayer}'. Draw a closed rectangle/polygon on that layer first.";

                // 2. Count everything vs. everything inside/crossing the polygon. Done in LISP: the COM polygon
                //    selection modes are not reliable in BricsCAD (returned 0), ssget "_CP" is.
                var poly = new StringBuilder("'(");
                foreach (var p in best)
                    poly.Append('(').Append(p[0].ToString("R", CultureInfo.InvariantCulture)).Append(' ')
                        .Append(p[1].ToString("R", CultureInfo.InvariantCulture)).Append(" 0.0) ");
                poly.Append(')');

                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bricsai_crop_" + Guid.NewGuid().ToString("N") + ".txt").Replace('\\', '/');
                try
                {
                    (int total, int inside)? c1 = CountViaLisp(doc, poly.ToString(), tmp, null);
                    if (c1 == null) return "Error: BricsCAD did not report the entity counts (command line busy?). Nothing changed.";
                    int total = c1.Value.total, keep = c1.Value.inside;

                    if (keep == 0)
                        return $"Aborted: nothing was found inside or crossing the '{safeLayer}' polygon. Nothing changed.";

                    int outside = total - keep;
                    string polyInfo = $"{best.Count}-vertex polygon, area {bestArea:0.##}" + (candidates > 1 ? $" (largest of {candidates} closed polylines on '{safeLayer}')" : "");
                    if (!apply)
                        return $"DRY RUN: {outside} of {total} entities lie fully outside the crop area ({polyInfo}); {keep} inside/crossing would be kept. Entities on locked or frozen layers cannot be erased and would stay. Nothing was changed. Call again with apply=true to erase.";

                    // 3. Erase: ALL minus the inside/crossing set. ERASE skips locked/frozen layers.
                    string erase = "(if (setq ba_in (ssget \"_CP\" " + poly + ")) (command \"_.ERASE\" \"_ALL\" \"_R\" ba_in \"\"))";
                    (int total, int inside)? c2 = CountViaLisp(doc, poly.ToString(), tmp, erase);
                    if (c2 == null) return "Error: erase was sent but BricsCAD did not report the new counts. Check the drawing.";
                    int after = c2.Value.total;
                    int erased = total - after;
                    string note = after > keep
                        ? $" {after - keep} outside entities remain (on locked/frozen layers) - unlock those layers and run again if they should go."
                        : "";
                    return $"Crop applied ({polyInfo}): erased {erased} entities outside the crop area; {after} remain.{note} The '{safeLayer}' polygon itself was kept.";
                }
                finally { try { System.IO.File.Delete(tmp); } catch { } }
            }
            catch (Exception ex)
            {
                return $"Error in crop to area: {ex.Message}";
            }
        }

        /// <summary>Optionally runs <paramref name="pre"/> LISP, then has BricsCAD write "total|inside" to a temp file and reads it.</summary>
        private static (int total, int inside)? CountViaLisp(dynamic doc, string poly, string file, string? pre)
        {
            try { System.IO.File.Delete(file); } catch { }
            doc.SendCommand("\x03\x03");
            if (pre != null) { doc.SendCommand(pre + "\n"); System.Threading.Thread.Sleep(500); }
            string lisp = "(progn (setq ba_a (ssget \"_X\")) (setq ba_b (ssget \"_CP\" " + poly + ")) " +
                          "(setq ba_f (open \"" + file + "\" \"w\")) " +
                          "(write-line (strcat (itoa (if ba_a (sslength ba_a) 0)) \"|\" (itoa (if ba_b (sslength ba_b) 0))) ba_f) (close ba_f))\n";
            doc.SendCommand(lisp);
            for (int t = 0; t < 240; t++)   // up to ~2 minutes (ERASE on a big drawing can be slow)
            {
                System.Threading.Thread.Sleep(500);
                try
                {
                    var parts = System.IO.File.ReadAllText(file).Trim().Split('|');
                    if (parts.Length == 2 && int.TryParse(parts[0], out int a) && int.TryParse(parts[1], out int b)) return (a, b);
                }
                catch { }
            }
            return null;
        }

        private static dynamic NewSet(dynamic selectionSets, string name)
        {
            try { selectionSets.Item(name).Delete(); } catch { }
            return selectionSets.Add(name);
        }

        private static double ShoelaceArea(List<double[]> p)
        {
            double s = 0;
            for (int i = 0; i < p.Count; i++)
            {
                var a = p[i]; var b = p[(i + 1) % p.Count];
                s += a[0] * b[1] - b[0] * a[1];
            }
            return s / 2.0;
        }
    }
}
