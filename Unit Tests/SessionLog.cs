using System;
using System.IO;
using System.Linq;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using IICMD;

namespace Tests {

    [TestClass]
    public class SessionLogTests {

        [TestMethod]
        public void CsvField_QuotesAndDefusesFormulas () {
            Assert.AreEqual ("plain", SessionLog.CsvField ("plain"));
            Assert.AreEqual ("\"a, b\"", SessionLog.CsvField ("a, b"));
            Assert.AreEqual ("\"say \"\"hi\"\"\"", SessionLog.CsvField ("say \"hi\""));
            Assert.AreEqual ("'=HYPERLINK(1)", SessionLog.CsvField ("=HYPERLINK(1)"));
            Assert.AreEqual ("-5", SessionLog.CsvField ("-5"));
        }

        [TestMethod]
        public void Strip_IsAnimatedSvgBesideTheLog () {
            string dir = Path.Combine (Path.GetTempPath (), "ii-strip-" + Guid.NewGuid ().ToString ("N"));

            try {
                II.Rhythm.Strip strip = new (II.Lead.Values.ECG_II, null);
                var points = Enumerable.Range (0, 61).Select (i => new II.Drawing.PointD (i / 10d, System.Math.Sin (i))).ToList ();

                Assert.IsNull (StripRecorder.ToSvg (points.Take (1).ToList (), strip, "x"));        // Nothing traced yet

                string svg = StripRecorder.ToSvg (points, strip, "ECG <II> & more")!;
                System.Xml.Linq.XDocument doc = System.Xml.Linq.XDocument.Parse (svg);         // Well-formed, title escaped
                System.Xml.Linq.XNamespace ns = "http://www.w3.org/2000/svg";
                Assert.AreEqual ("ECG <II> & more", doc.Root!.Element (ns + "title")!.Value);
                Assert.AreEqual (61, doc.Root.Element (ns + "path")!.Attribute ("d")!.Value.Count (c => c is 'M' or 'L'));
                Assert.AreEqual ("indefinite", doc.Root.Descendants (ns + "animate").Single ().Attribute ("repeatCount")!.Value);

                SessionLog log = new ("Room 1", "Test", dir);

                /* Samples: evenly spaced, the same trace; a half-filled strip gives none rather than a false flat line */
                double [] samples = StripRecorder.Resample (points, 6)!;
                Assert.AreEqual (3000, samples.Length);
                Assert.AreEqual (System.Math.Round (System.Math.Sin (10), 3), samples [500]);                  // t = 1.0 s is point 10
                Assert.AreEqual (System.Math.Round ((System.Math.Sin (10) + System.Math.Sin (11)) / 2, 3), samples [525], 0.02);   // Between points
                Assert.IsNull (StripRecorder.Resample (points.Skip (30).ToList (), 6));

                SessionLog.Vitals v = new (107, 88, 54, 89, 28, 30, 37.0, "Sinus Rhythm");
                string Json (int id, System.DateTime utc, double elapsed)
                    => StripRecorder.ToJson (samples, strip, "Sinus Rhythm", 107, id, log.RunId, utc, elapsed);

                string path = log.WriteStrip (svg, Json, "ECG_II", "Baseline", "step-uuid-1", v);
                string path2 = log.WriteStrip (svg, Json, "ECG_II", "Baseline", "step-uuid-1", v);    // Same second
                Assert.AreNotEqual (path, path2);
                Assert.IsTrue (File.Exists (path) && File.Exists (path2));
                Assert.AreEqual (svg, File.ReadAllText (path));
                Assert.AreEqual (Path.GetDirectoryName (log.FilePath), Path.GetDirectoryName (path));

                string [] rows = File.ReadAllLines (log.FilePath);
                StringAssert.Contains (rows [1], $",strip,Baseline,{Path.GetFileName (path)},107,88,54,89,28,30,37.0,Sinus Rhythm,");
                StringAssert.Contains (rows [2], $",strip,Baseline,{Path.GetFileName (path2)},");

                /* The JSON names its capture and run, and carries the same time as its log row */
                using System.Text.Json.JsonDocument parsed = System.Text.Json.JsonDocument.Parse (File.ReadAllText (Path.ChangeExtension (path2, ".json")));
                System.Text.Json.JsonElement j = parsed.RootElement;
                Assert.AreEqual ("ii-strip/3", j.GetProperty ("format").GetString ());
                Assert.AreEqual ("mV", j.GetProperty ("amplitude_unit").GetString ());
                Assert.AreEqual (1.0, j.GetProperty ("mv_per_unit").GetDouble ());
                Assert.IsFalse (j.GetProperty ("amplitude_validated").GetBoolean ());
                Assert.AreEqual (2, j.GetProperty ("capture_id").GetInt32 ());
                StringAssert.Contains (Path.GetFileName (path2), "_strip_002_");
                Assert.AreEqual (log.RunId, j.GetProperty ("run_id").GetString ());
                StringAssert.Contains (rows [2], "," + j.GetProperty ("captured_utc").GetString () + ",");
                Assert.AreEqual (rows [2].Split (',') [1], j.GetProperty ("elapsed_s").GetDouble ().ToString ("0.0", System.Globalization.CultureInfo.InvariantCulture));
                Assert.AreEqual (3000, j.GetProperty ("samples").GetArrayLength ());
                Assert.AreEqual (500, j.GetProperty ("hz").GetInt32 ());
                Assert.AreEqual ("ECG_II", j.GetProperty ("lead").GetString ());

                Assert.AreEqual ("AV Block 1st Degree", SessionLog.RhythmName (II.Cardiac_Rhythms.Values.AV_Block__1st_Degree));
            } finally {
                if (Directory.Exists (dir))
                    Directory.Delete (dir, true);
            }
        }

        [TestMethod]
        public void ElapsedNeverStepsBack_AcrossThreads () {
            string dir = Path.Combine (Path.GetTempPath (), "ii-sessionlog-" + Guid.NewGuid ().ToString ("N"));

            try {
                SessionLog log = new ("Room 1", "Test", dir);
                System.Threading.Tasks.Parallel.For (0, 400, i => log.Add ("vitals", "Baseline"));

                var rows = File.ReadAllLines (log.FilePath).Skip (1).Select (l => l.Split (',')).ToList ();
                Assert.AreEqual (400, rows.Count);
                for (int i = 0; i < rows.Count; i++) {
                    Assert.AreEqual ((i + 1).ToString (), rows [i] [^1]);                               // seq is file order
                    if (i > 0)
                        Assert.IsTrue (double.Parse (rows [i] [1], System.Globalization.CultureInfo.InvariantCulture)
                            >= double.Parse (rows [i - 1] [1], System.Globalization.CultureInfo.InvariantCulture));
                }
            } finally {
                if (Directory.Exists (dir))
                    Directory.Delete (dir, true);
            }
        }

        [TestMethod]
        public void SessionCode_LettersDigitsHyphensOnly () {
            Assert.AreEqual ("AB12-cd", SessionLog.CleanSessionCode ("  AB12-cd "));
            Assert.AreEqual ("", SessionLog.CleanSessionCode (null));                   // Clearing it is allowed
            Assert.IsNull (SessionLog.CleanSessionCode ("Jane Doe"));
            Assert.IsNull (SessionLog.CleanSessionCode ("=1+1"));
            Assert.IsNull (SessionLog.CleanSessionCode (new string ('a', 33)));
        }

        [TestMethod]
        public void LogWritesCsvAndReport () {
            string dir = Path.Combine (Path.GetTempPath (), "ii-sessionlog-" + Guid.NewGuid ().ToString ("N"));

            try {
                SessionLog log = new ("Room 1", "Chest <pain>", dir);
                SessionLog.Vitals v = new (80, 120, 80, 98, 16, 38, 37.0, "Sinus Rhythm");

                log.Add ("session_start", "Baseline", "Loaded x.ii", v);
                log.Add ("vitals", "Baseline", null, v);
                log.Add ("step", "VF arrest", "instructor: branch \"Gave wrong drug\"", v with { HR = 180 }, "step-uuid-1");
                log.Add ("vitals_override", "VF arrest", "HR 180→60", v with { HR = 60 });

                string [] lines = File.ReadAllLines (log.FilePath);
                Assert.AreEqual (5, lines.Length);                          // Header + 4 entries
                Assert.AreEqual (SessionLog.Header, lines [0]);

                /* Format 2: the last six fields never need quoting, so they split cleanly from the right */
                string [] tail = lines [3].Split (',') [^5..];
                Assert.AreEqual ("Sinus Rhythm", lines [3].Split (',') [^6]);            // Rhythm sits with the vitals
                Assert.AreEqual ("AV Block 1st Degree", SessionLog.RhythmName (II.Cardiac_Rhythms.Values.AV_Block__1st_Degree));
                StringAssert.EndsWith (lines [0], ",temp_c,rhythm,utc_time,step_uuid,run_id,log_version,seq");
                StringAssert.Matches (tail [0], new System.Text.RegularExpressions.Regex (@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$"));
                CollectionAssert.AreEqual (new [] { "step-uuid-1", log.RunId, "2", "3" }, tail [1..]);
                CollectionAssert.AreEqual (new [] { "1", "2", "3", "4" }, lines [1..].Select (l => l.Split (',') [^1]).ToArray ());   // seq: from 1, no gaps
                Assert.IsTrue (lines.Skip (1).All (l => l.Split (',') [^3] == log.RunId));          // Same run ID on every row
                StringAssert.Contains (lines [3], "\"instructor: branch \"\"Gave wrong drug\"\"\"");

                string html = File.ReadAllText (log.WriteReport (new [] { "Baseline", "VF arrest", "ROSC" }));
                StringAssert.Contains (html, "Chest &lt;pain&gt;");          // Encoded, not injected
                StringAssert.Contains (html, "<li>ROSC</li>");               // Authored but not reached
                Assert.IsFalse (html.Contains ("<li>Baseline</li>"));
                /* A run under 0.05 s has no chart; a slow first run after a build lasts longer and draws one.
                 * Either is right: the point is no divide-by-zero. (This line used to demand "no chart" and
                 * failed about once in twenty runs.) */
                Assert.IsTrue (html.Contains ("Not enough vitals samples") || html.Contains ("<svg"));
            } finally {
                if (Directory.Exists (dir))
                    Directory.Delete (dir, true);
            }
        }
    }
}
