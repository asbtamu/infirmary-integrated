"""Tests for mirror_relay.py:  py -m unittest test_mirror_relay  (run from this folder)"""
import threading
import unittest
from http.server import ThreadingHTTPServer
from urllib.parse import urlencode
from urllib.request import urlopen

import mirror_relay
from mirror_relay import Handler, Store

A, E = "ACCESSHASH", "EDITHASH"


class StoreTests(unittest.TestCase):
    def setUp(self) -> None:
        self.s = Store()
        self.assertEqual(self.s.post("ROOM", A, E, "p1", "2026/01/01 00:00:01"), "ENTRY_ADDED")

    def test_post_without_seen_behaves_as_before(self) -> None:
        self.assertEqual(self.s.post("ROOM", A, E, "p2", "2026/01/01 00:00:02"), "ENTRY_UPDATED")
        self.assertEqual(self.s.post("ROOM", A, "WRONG", "p3", "2026/01/01 00:00:03"), "BAD_PASSWORD")
        self.assertEqual(self.s.get("ROOM", A), "2026/01/01 00:00:02\np2\n")

    def test_seen_current_is_accepted(self) -> None:
        self.assertEqual(self.s.post("ROOM", A, E, "p2", "2026/01/01 00:00:02", seen="2026/01/01 00:00:01"),
                         "ENTRY_UPDATED")

    def test_seen_stale_is_refused_and_hands_back_the_room(self) -> None:
        # A second writer (the EHR) posts with no "seen": never refused
        self.assertEqual(self.s.post("ROOM", A, E, "ehr", "2026/01/01 00:00:05", source="simehr"), "ENTRY_UPDATED")
        # II Command still thinks the room is at :01
        reply = self.s.post("ROOM", A, E, "cmd", "2026/01/01 00:00:06", seen="2026/01/01 00:00:01")
        self.assertEqual(reply, "CONFLICT\n2026/01/01 00:00:05\nehr\nsimehr\n")
        self.assertEqual(self.s.get("ROOM", A), "2026/01/01 00:00:05\nehr\n")      # Nothing was stored
        # Having adopted :05, its next post goes through and the source is its own again
        self.assertEqual(self.s.post("ROOM", A, E, "cmd", "2026/01/01 00:00:07", seen=" 2026/01/01 00:00:05 "),
                         "ENTRY_UPDATED")
        self.assertEqual(self.s.post("ROOM", A, E, "x", "2026/01/01 00:00:08", seen="stale"),
                         "CONFLICT\n2026/01/01 00:00:07\ncmd\n\n")

    def test_wrong_edit_password_never_sees_the_room(self) -> None:
        self.assertEqual(self.s.post("ROOM", A, "WRONG", "x", "2026/01/01 00:00:09", seen="stale"), "BAD_PASSWORD")

    def test_bad_source_is_dropped(self) -> None:
        self.s.post("ROOM", A, E, "p2", "2026/01/01 00:00:02", source="not ok\nCONFLICT")
        self.assertTrue(self.s.post("ROOM", A, E, "x", "t", seen="stale").endswith("\np2\n\n"))

    def test_observe_does_not_mark_the_room_as_receiving(self) -> None:
        self.assertEqual(self.s.get("ROOM", A, observe=True), "2026/01/01 00:00:01\np1\n")
        self.assertEqual(self.s.status("ROOM", E), "")                              # No room PC has read it
        self.assertEqual(self.s.get("ROOM", "WRONG", observe=True), "")
        self.s.get("ROOM", A)
        self.assertEqual(self.s.status("ROOM", E), "0")


class HttpTests(unittest.TestCase):
    def test_fields_reach_the_store_over_http(self) -> None:
        Handler.store = Store()
        srv = ThreadingHTTPServer(("127.0.0.1", 0), Handler)                        # Port 0: any free port
        threading.Thread(target=srv.serve_forever, daemon=True).start()
        self.addCleanup(srv.server_close)
        self.addCleanup(srv.shutdown)

        def call(route: str, **q: str) -> str:
            with urlopen("http://127.0.0.1:%d/%s?%s" % (srv.server_port, route, urlencode(q))) as r:
                return r.read().decode("ascii")

        post = dict(accession="ROOM", key_access=A, key_edit=E)
        self.assertEqual(call("mirror_post.php", **post, patient="p1", updated="2026/01/01 00:00:01",
                              source="simehr"), "ENTRY_ADDED")
        self.assertEqual(call("mirror_post.php", **post, patient="p2", updated="2026/01/01 00:00:02", seen="old"),
                         "CONFLICT\n2026/01/01 00:00:01\np1\nsimehr\n")
        self.assertEqual(call("mirror_get.php", accession="ROOM", accesshash=A, observe="1"),
                         "2026/01/01 00:00:01\np1\n")
        self.assertEqual(call("mirror_status.php", accession="ROOM", key_edit=E), "")


if __name__ == "__main__":
    mirror_relay.log.disabled = True
    unittest.main()
