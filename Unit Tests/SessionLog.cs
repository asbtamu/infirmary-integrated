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
                StringAssert.Contains (html, "Not enough vitals samples");    // Run lasted < 0.1 s: no chart, no divide-by-zero
            } finally {
                if (Directory.Exists (dir))
                    Directory.Delete (dir, true);
            }
        }
    }
}
