using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using II;
using II.Server;

namespace Tests {

    /* Drives II Server/mirror_relay.py through II's real client code (Mirror.PostStep / GetStep), so the
     * relay is proven against what II actually sends, '+'-as-space quirk included. Needs Python on PATH. */
    [TestClass]
    public class MirrorRelayTests {
        private static Process? _Relay;
        private static string _Url = "";

        [ClassInitialize]
        public static async Task Start (TestContext _) {
            int port;
            using (TcpListener l = new (IPAddress.Loopback, 0)) { l.Start (); port = ((IPEndPoint)l.LocalEndpoint).Port; }

            string script = Path.GetFullPath (@"..\..\..\..\II Server\mirror_relay.py");
            try {
                _Relay = Process.Start (new ProcessStartInfo ("python", $"-I \"{script}\" --bind 127.0.0.1 --port {port}") {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                });
            } catch (System.ComponentModel.Win32Exception) {
                return;                                     // No Python: tests report Inconclusive
            }

            _Url = $"http://127.0.0.1:{port}/";
            for (int i = 0; i < 50; i++) {                  // Wait for the listener
                try { using TcpClient c = new ("127.0.0.1", port); return; } catch { await Task.Delay (100); }
            }
        }

        [ClassCleanup]
        public static void Stop () => _Relay?.Kill ();

        private static Mirror Host (string editPw = "EDIT1") => new (new II.Timer ()) {
            Status = Mirror.Statuses.HOST, ServerAddress = _Url, Accession = $"T{Guid.NewGuid ():N}".Substring (0, 12).ToUpperInvariant (),
            PasswordAccess = "ACCESS1", PasswordEdit = editPw,
        };

        private static async Task<Scenario.Step> StepWithHR (int hr) {
            Scenario.Step step = new (new II.Timer ()) { Physiology = new Physiology (new II.Timer ()) };
            await step.Physiology.Load ($"HR:{hr}\nNSBP:131\nT:37.4\n");
            step.Physiology.Updated = DateTime.UtcNow;
            return step;
        }

        /* About one step in sixty encrypts to text starting with "+". Such a step used to be lost on the
         * way to the room: the "+" became a space in the URL and the reader trimmed it off. */
        [TestMethod]
        public async Task StepStartingWithPlus_ReachesTheRoom () {
            if (_Relay is null) { Assert.Inconclusive ("python not available"); return; }

            Scenario.Step step;
            do {
                step = await StepWithHR (141);
            } while (!Encryption.EncryptAES (step.Save ()).StartsWith ('+'));

            Mirror host = Host ();
            Server server = new (new II.Timer ());
            Assert.AreEqual (Server.ServerResponse.Success, await host.PostStep (step, server));

            Mirror client = new (new II.Timer ()) {
                Status = Mirror.Statuses.CLIENT, ServerAddress = _Url, Accession = host.Accession, PasswordAccess = host.PasswordAccess,
            };
            (Server.ServerResponse resp, Scenario.Step? got) = await server.Get_StepMirror (client);
            Assert.AreEqual (Server.ServerResponse.Success, resp);
            Assert.AreEqual (141, got?.Physiology?.HR);
        }

        /* No relay address must never fall back to upstream's public server */
        [TestMethod]
        public async Task NoServerAddress_FailsClosed () {
            Assert.AreEqual ("", Mirror.DefaultServer);

            Mirror m = new (new II.Timer ()) { Status = Mirror.Statuses.HOST, Accession = "NOSERVER", PasswordEdit = "E" };
            Assert.AreEqual ("", m.ServerAddress);

            Assert.AreEqual (Server.ServerResponse.ErrorNameResolution, await Server.Post_StepMirror (m, "HR:80", DateTime.UtcNow));
            Assert.AreEqual (Server.ServerResponse.ErrorNameResolution, (await new Server (new II.Timer ()).Get_StepMirror (m)).Item1);
            Assert.IsFalse ((await Server.Get_MirrorReadAge (m)).Supported);
        }

        [TestMethod]
        public async Task PostThenGet_RoundTripsThroughRelay () {
            if (_Relay is null) Assert.Inconclusive ("Python not available");

            Mirror host = Host ();
            Server server = new (new II.Timer ());
            Assert.AreEqual (Server.ServerResponse.Success, await host.PostStep (await StepWithHR (123), server));
            Assert.AreEqual (Server.ServerResponse.Success, await host.PostStep (await StepWithHR (124), server));   // ENTRY_UPDATED

            Assert.AreEqual ((true, (int?)null), await Server.Get_MirrorReadAge (host));    // Nobody has read it yet

            Mirror client = new (new II.Timer ()) {
                Status = Mirror.Statuses.CLIENT, ServerAddress = _Url, Accession = host.Accession, PasswordAccess = "ACCESS1",
            };
            Scenario.Step received = new (new II.Timer ());
            Assert.AreEqual (Server.ServerResponse.Success, await client.GetStep (received, server));
            Assert.AreEqual (124, received.Physiology?.VS_Settings.HR);
            Assert.AreEqual (131, received.Physiology?.VS_Settings.NSBP);

            var (supported, age) = await Server.Get_MirrorReadAge (host);
            Assert.IsTrue (supported);
            Assert.IsTrue (age is >= 0 and <= 2, $"age {age}");
        }

        /* http.server rejects a request line over 64 KB (414); a full step must stay far below it */
        [TestMethod]
        public void FullStep_FitsRelayRequestLine () {
            Scenario.Step step = new (new II.Timer ()) { Physiology = new Physiology (new II.Timer ()) };
            int length = Encryption.EncryptAES (step.Save ()).Length + 300;      // + accession, hashes, date, path
            Console.WriteLine ($"post request line ~{length} bytes");
            Assert.IsTrue (length < 16 * 1024, $"step post is {length} bytes; the relay's limit is 65536");
        }

        /* What an EHR does: a patient posted straight to the relay, percent-encoded, naming itself */
        private static readonly HttpClient _Ehr = new ();

        private static async Task<string> EhrPost (string accession, int hr, DateTime updated) {
            string text = $"> Begin: Physiology\n{(await StepWithHR (hr)).Physiology!.Save ()}> End: Physiology\n";
            return await _Ehr.GetStringAsync ($"{_Url}mirror_post.php?accession={accession}"
                + $"&key_access={Encryption.HashSHA256 ("ACCESS1")}&key_edit={Encryption.HashSHA256 ("EDIT1")}"
                + $"&patient={Uri.EscapeDataString (Encryption.EncryptAES (text))}"
                + $"&updated={Uri.EscapeDataString (II.Utility.DateTime_ToString (updated)!)}&source=simehr");
        }

        /* The room as the relay holds it, read without counting as a room PC */
        private static async Task<string> Peek (string accession) {
            string [] lines = (await _Ehr.GetStringAsync ($"{_Url}mirror_get.php?accession={accession}"
                + $"&accesshash={Encryption.HashSHA256 ("ACCESS1")}&observe=1")).Split ('\n');
            return lines.Length > 1 ? Encryption.DecryptAES (lines [1].Replace (' ', '+')) : "";     // Not trimmed: see below
        }

        private static async Task<bool> RelayShowsHR (string accession, int hr) {
            for (int i = 0; i < 50; i++) {                  // An operator's post is sent without being awaited
                if ((await Peek (accession)).Split ('\n').Any (l => l.Trim () == $"HR:{hr}")) return true;
                await Task.Delay (100);
            }
            return false;
        }

        /* II Command sharing a room with an EHR: the EHR's patient is adopted and logged, not overwritten
         * by the 5 s re-post, and an operator's change still replaces it */
        [TestMethod]
        public async Task SecondWriter_IsAdoptedAndOperatorStillWins () {
            if (_Relay is null) Assert.Inconclusive ("Python not available");

            string dir = Path.Combine (Path.GetTempPath (), "ii-adopt-" + Guid.NewGuid ().ToString ("N"));
            Directory.CreateDirectory (dir);

            try {
                Scenario authored = new (new II.Timer (), true) { Name = "Test" };
                string body = $"> Begin: Scenario\n{await authored.Save ()}> End: Scenario\n";
                string file = Path.Combine (dir, "test.ii");
                System.IO.File.WriteAllText (file, $".ii:t1\n{Encryption.HashSHA256 (body)}\n{Encryption.EncryptAES (body)}");

                using System.Timers.Timer main = new ();
                using IICMD.RoomSession room = new (main) { RoomName = "Room 1", LogFolder = dir };
                Assert.IsTrue (await room.LoadScenarioFile (file));

                string accession = Host ().Accession;
                Assert.AreEqual (Server.ServerResponse.Success, await room.StartBroadcast (_Url, accession, "ACCESS1", "EDIT1"));
                Assert.AreEqual (Server.ServerResponse.Success, await room.PostCurrentStep (repost: true));    // Nothing to adopt
                Assert.AreNotEqual (133, room.Physiology!.VS_Settings.HR);
                int was = room.Physiology.VS_Settings.HR;

                /* The EHR posts; its clock is ahead of ours */
                Assert.AreEqual ("ENTRY_UPDATED", await EhrPost (accession, 133, DateTime.UtcNow.AddSeconds (30)));

                Assert.AreEqual (Server.ServerResponse.Success, await room.PostCurrentStep (repost: true));
                Assert.AreEqual (133, room.Physiology.VS_Settings.HR);
                Assert.AreEqual (131, room.Physiology.VS_Settings.NSBP);
                Assert.IsTrue (await RelayShowsHR (accession, 133));                 // Not overwritten

                List<IICMD.SessionLog.Entry> overrides = room.Log!.Entries.Where (e => e.Event == "vitals_override").ToList ();
                Assert.AreEqual (1, overrides.Count);
                StringAssert.StartsWith (overrides [0].Detail, "[simehr] ");
                StringAssert.Contains (overrides [0].Detail, $"HR {was}→133");
                Assert.AreEqual (133, overrides [0].Vitals!.HR);

                /* The next re-posts carry the adopted patient, are accepted, and log nothing more */
                Assert.AreEqual (Server.ServerResponse.Success, await room.PostCurrentStep (repost: true));
                Assert.AreEqual (Server.ServerResponse.Success, await room.PostCurrentStep (repost: true));
                Assert.IsTrue (await RelayShowsHR (accession, 133));
                Assert.AreEqual (1, room.Log.Entries.Count (e => e.Event == "vitals_override"));

                /* A room PC accepts II Command's re-post as newer than the EHR's post it already applied */
                Mirror client = new (new II.Timer ()) {
                    Status = Mirror.Statuses.CLIENT, ServerAddress = _Url, Accession = accession, PasswordAccess = "ACCESS1",
                    PatientUpdated = DateTime.UtcNow.AddSeconds (30),
                };
                Assert.AreEqual ((true, (int?)null), await Server.Get_MirrorReadAge (room.Mirror));   // Peek never counted as a room PC
                Scenario.Step received = new (new II.Timer ());
                await client.GetStep (received, new Server (new II.Timer ()));
                Assert.AreEqual (133, received.Physiology?.VS_Settings.HR);

                /* The EHR posts again, then the operator edits the card before the next re-post: the operator's is the later change */
                Assert.AreEqual ("ENTRY_UPDATED", await EhrPost (accession, 140, DateTime.UtcNow.AddSeconds (60)));
                await room.ApplyVitalOverrides (new Dictionary<IICMD.RoomSession.Vital, double> { [IICMD.RoomSession.Vital.HR] = 90 });
                Assert.IsTrue (await RelayShowsHR (accession, 90));

                Server.ServerResponse again = Server.ServerResponse.NA;         // NA: the operator's post is still finishing
                for (int i = 0; i < 100 && again == Server.ServerResponse.NA; i++, await Task.Delay (20))
                    again = await room.PostCurrentStep (repost: true);
                Assert.AreEqual (Server.ServerResponse.Success, again);
                Assert.AreEqual (90, room.Physiology.VS_Settings.HR);
                Assert.IsTrue (await RelayShowsHR (accession, 90));
                Assert.AreEqual ("HR 133→90", room.Log.Entries.Last (e => e.Event == "vitals_override").Detail);
            } finally {
                try { Directory.Delete (dir, true); } catch { }
            }
        }

        /* About one post in 64 encrypts to base64 that begins with '+'. A writer that sends it unescaped,
         * as II builds before the escaping fix do, has it stored with a leading space; a refused post must
         * still hand that patient back readable. */
        [TestMethod]
        public async Task RefusedPost_ReadsAPatientStoredWithALeadingSpace () {
            if (_Relay is null) Assert.Inconclusive ("Python not available");

            string text = "";
            for (int i = 0; !Encryption.EncryptAES (text = $"HR:{i}\n").StartsWith ('+'); i++) ;

            Mirror host = Host ();
            Assert.AreEqual ("ENTRY_ADDED", await _Ehr.GetStringAsync ($"{_Url}mirror_post.php?accession={host.Accession}"
                + $"&key_access={Encryption.HashSHA256 ("ACCESS1")}&key_edit={Encryption.HashSHA256 ("EDIT1")}"
                + $"&patient={Encryption.EncryptAES (text)}&updated=2026/01/01%2000:00:01"));        // Unescaped on purpose
            StringAssert.Contains (await _Ehr.GetStringAsync ($"{_Url}mirror_get.php?accession={host.Accession}"
                + $"&accesshash={Encryption.HashSHA256 ("ACCESS1")}&observe=1"), "\n ");                // Stored with the space

            host.Seen = "stale";
            Assert.AreEqual (Server.ServerResponse.Conflict, await Server.Post_StepMirror (host, "HR:1\n", DateTime.UtcNow.AddSeconds (1)));
            Assert.AreEqual (text, host.Conflict?.Patient);
        }

        [TestMethod]
        public async Task WrongPasswords_AreRefused () {
            if (_Relay is null) Assert.Inconclusive ("Python not available");

            Mirror host = Host ();
            Server server = new (new II.Timer ());
            await host.PostStep (await StepWithHR (80), server);

            Mirror intruder = Host ("WRONG");
            intruder.Accession = host.Accession;
            Assert.AreEqual (Server.ServerResponse.ErrorCredentials, await intruder.PostStep (await StepWithHR (30), server));
            Assert.AreEqual ((true, (int?)null), await Server.Get_MirrorReadAge (intruder));

            Mirror client = new (new II.Timer ()) {
                Status = Mirror.Statuses.CLIENT, ServerAddress = _Url, Accession = host.Accession, PasswordAccess = "NOPE",
            };
            Assert.AreEqual (Server.ServerResponse.ErrorCredentials, await client.GetStep (new Scenario.Step (new II.Timer ()), server));
        }
    }
}
