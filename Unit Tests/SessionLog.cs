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
                string path = log.WriteStrip (svg, "ECG_II", "Baseline", "step-uuid-1", new SessionLog.Vitals (107, 88, 54, 89, 28, 30, 37.0));
                Assert.AreEqual (svg, File.ReadAllText (path));
                Assert.AreEqual (Path.GetDirectoryName (log.FilePath), Path.GetDirectoryName (path));
                StringAssert.Contains (File.ReadAllLines (log.FilePath) [1], $",strip,Baseline,{Path.GetFileName (path)},107,88,54,89,28,30,37.0,");
            } finally {
                if (Directory.Exists (dir))
                    Directory.Delete (dir, true);
            }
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

                /* Format 2: the last five fields never need quoting, so they split cleanly from the right */
                string [] tail = lines [3].Split (',') [^4..];
                Assert.AreEqual ("Sinus Rhythm", lines [3].Split (',') [^5]);            // Rhythm sits with the vitals
                StringAssert.EndsWith (lines [0], ",temp_c,rhythm,utc_time,step_uuid,run_id,log_version");
                StringAssert.Matches (tail [0], new System.Text.RegularExpressions.Regex (@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$"));
                CollectionAssert.AreEqual (new [] { "step-uuid-1", log.RunId, "2" }, tail [1..]);
                Assert.IsTrue (lines.Skip (1).All (l => l.EndsWith ($",{log.RunId},2")));   // Same run ID on every row
                StringAssert.Contains (lines [3], "\"instructor: branch \"\"Gave wrong drug\"\"\"");

                string html = File.ReadAllText (log.WriteReport (new [] { "Baseline", "VF arrest", "ROSC" }));
                StringAssert.Contains (html, "Chest &lt;pain&gt;");          // Encoded, not injected
                StringAssert.Contains (html, "<li>ROSC</li>");               // Authored but not reached
                Assert.IsFalse (html.Contains ("<li>Baseline</li>"));
                StringAssert.Contains (html, "Not enough vitals samples");    // Run lasted < 0.1 s: no chart, no divide-by-zero
            } finally {
                if (Directory.Exists (dir))
                    Directory.Delete (dir, true);
            }
        }
    }
}
