/* StripRecorder.cs
 * Infirmary Integrated Command
 *
 * Keeps one room's rhythm strip filled the way II:SIM's patient monitor does (II Library's Strip,
 * fed by the room's physiology events), so "what the monitor showed just now" can be captured
 * at any moment without a monitor attached. ToSvg() writes that capture as a small animated
 * image for a chart or debrief: the trace, with a monitor-style sweep that loops.
 *
 * A capture is a record of one moment, not a live feed. It carries no patient or learner identity.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;

using II;
using II.Drawing;
using II.Rhythm;

namespace IICMD {

    public class StripRecorder {
        public Strip Strip { get; }

        public StripRecorder (Lead.Values lead, II.Timer timer)
            => Strip = new Strip (lead, timer);

        public string LeadName => Strip.Lead?.Value.ToString () ?? "";

        /* Mirrors DeviceMonitor.OnPhysiologyEvent. The monitor scrolls its strips on a draw timer; with
         * nothing to draw here, scrolling at each event (several per beat) keeps the strip in step. */
        public void OnPhysiologyEvent (object? sender, Physiology.PhysiologyEventArgs e) {
            Physiology? p = e.Physiology;
            Strip.Scroll ();

            switch (e.EventType) {
                default: break;

                case Physiology.PhysiologyEventTypes.Vitals_Change:
                    Strip.ClearFuture (p);
                    Strip.Add_Baseline (p);
                    break;

                case Physiology.PhysiologyEventTypes.Defibrillation: Strip.Add_Beat__Cardiac_Defibrillation (p); break;
                case Physiology.PhysiologyEventTypes.Pacermaker_Spike: Strip.Add_Beat__Cardiac_Pacemaker (p); break;
                case Physiology.PhysiologyEventTypes.Cardiac_Baseline: Strip.Add_Beat__Cardiac_Baseline (p); break;
                case Physiology.PhysiologyEventTypes.Cardiac_Atrial_Electric: Strip.Add_Beat__Cardiac_Atrial_Electrical (p); break;
                case Physiology.PhysiologyEventTypes.Cardiac_Ventricular_Electric: Strip.Add_Beat__Cardiac_Ventricular_Electrical (p); break;
                case Physiology.PhysiologyEventTypes.Cardiac_Atrial_Mechanical: Strip.Add_Beat__Cardiac_Atrial_Mechanical (p); break;
                case Physiology.PhysiologyEventTypes.Cardiac_Ventricular_Mechanical: Strip.Add_Beat__Cardiac_Ventricular_Mechanical (p); break;
                case Physiology.PhysiologyEventTypes.IABP_Balloon_Inflation: Strip.Add_Beat__IABP_Balloon (p); break;
                case Physiology.PhysiologyEventTypes.Respiratory_Baseline: Strip.Add_Breath__Respiratory_Baseline (p); break;
                case Physiology.PhysiologyEventTypes.Respiratory_Inspiration: Strip.Add_Breath__Respiratory_Inspiration (p); break;
                case Physiology.PhysiologyEventTypes.Respiratory_Expiration: Strip.Add_Breath__Respiratory_Expiration (p); break;
            }
        }

        /* A step change swaps in a new Physiology: what was queued ahead belongs to the old one */
        public void Restart (Physiology? p) {
            Strip.Scroll ();
            Strip.ClearFuture (p);
            Strip.Add_Baseline (p);
        }

        /* The on-screen window (0 = oldest, DisplayLength = now), copied so the caller owns it */
        public List<PointD> Snapshot () {
            Strip.Scroll ();

            lock (Strip.lockPoints) {
                return Strip.Points?
                    .Where (p => p.X >= 0 && p.X <= Strip.DisplayLength)
                    .Select (p => new PointD (p.X, p.Y))
                    .ToList () ?? new ();
            }
        }

        public const int SampleRate = 500;       // Fine enough for caliper measurements
        public const double CoverageSlack = 0.5;

        /* The trace as evenly spaced samples, oldest first, for a consumer that draws it itself (SimEHR's
         * monitor takes {hz, seconds, samples}). Null unless the points span the whole window: a half-filled
         * strip padded with zeros would read as asystole, so a capture waits for a full one instead. */
        public static double []? Resample (IReadOnlyList<PointD> points, double seconds, int hz = SampleRate) {
            if (points.Count < 2 || points [0].X > CoverageSlack || points [^1].X < seconds - CoverageSlack)
                return null;

            double [] samples = new double [(int)System.Math.Round (seconds * hz)];

            for (int i = 0, j = 0; i < samples.Length; i++) {
                double t = i / (double)hz;

                while (j < points.Count - 2 && points [j + 1].X < t)
                    j++;

                PointD a = points [j], b = points [j + 1];
                double span = b.X - a.X;
                double v = span <= 0 ? a.Y : a.Y + ((b.Y - a.Y) * System.Math.Clamp ((t - a.X) / span, 0, 1));

                samples [i] = System.Math.Round (v, 3);
            }

            return samples;
        }

        /* The data twin of the SVG. Amplitude is II's own drawing scale (about -1 to 1, up is positive), not millivolts.
         * captured_utc and elapsed_s are the strip's last sample and equal its log row's utc_time and elapsed_s. */
        public static string ToJson (double [] samples, Strip strip, string? rhythm, int? hr,
            int captureId, string runId, DateTime capturedUtc, double elapsed)
            => JsonSerializer.Serialize (new {
                format = "ii-strip/3", source = "infirmary-integrated", synthetic = true,
                /* II names these values mV and derives every lead from lead II on one scale, but nobody has
                 * checked them against real recordings: nominal until clinical review says otherwise */
                amplitude_unit = "mV", mv_per_unit = 1.0, amplitude_validated = false,
                capture_id = captureId, run_id = runId,
                captured_utc = capturedUtc.ToString ("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                elapsed_s = elapsed,
                lead = strip.Lead?.Value.ToString (), rhythm, hr,
                seconds = strip.DisplayLength, hz = SampleRate, samples,
            });

        public const int Width = 600, Height = 160, SweepWidth = 24;

        /* Animated SVG: it works in an <img> like a GIF, but is a few KB, sharp at any size and needs no
         * encoder. The loop is a blank bar crossing the trace once per strip length, as a monitor's sweep
         * does. Viewers who ask for reduced motion get the still trace. Returns null if there is no trace. */
        public static string? ToSvg (IReadOnlyList<PointD> points, Strip strip, string title) {
            if (points.Count < 2)
                return null;

            PointD? offset = null, multiplier = null;
            Tracing.CalculateOffsets (strip, Width, Height, ref offset, ref multiplier);

            static string F (double d) => d.ToString ("0.#", CultureInfo.InvariantCulture);

            StringBuilder path = new ();
            foreach (PointD p in points) {
                double x = System.Math.Clamp ((p.X * multiplier!.X) + offset!.X, 0, Width);
                double y = System.Math.Clamp ((p.Y * multiplier.Y) + offset.Y, 0, Height);
                path.Append (path.Length == 0 ? 'M' : 'L').Append (F (x)).Append (' ').Append (F (y));
            }

            string label = WebUtility.HtmlEncode (title);
            string seconds = F (strip.DisplayLength);

            return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {Width} {Height}\" role=\"img\" aria-label=\"{label}\">\n"
                + $"<title>{label}</title>\n"
                + "<style>@media (prefers-reduced-motion: reduce) { .sweep { display: none } }</style>\n"
                + $"<rect width=\"{Width}\" height=\"{Height}\" fill=\"#000\"/>\n"
                + $"<path d=\"{path}\" fill=\"none\" stroke=\"#00d000\" stroke-width=\"1.6\" stroke-linejoin=\"round\"/>\n"
                + $"<rect class=\"sweep\" x=\"-{SweepWidth}\" y=\"0\" width=\"{SweepWidth}\" height=\"{Height}\" fill=\"#000\">"
                + $"<animate attributeName=\"x\" from=\"-{SweepWidth}\" to=\"{Width}\" dur=\"{seconds}s\" repeatCount=\"indefinite\"/></rect>\n"
                + "</svg>\n";
        }
    }
}
