"""muse_bridge.py emergency が非常用の口へ正しい形で置き、結果を待つことの確認。"""
import contextlib, io, json, os, sys, unittest
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(os.path.dirname(HERE)))
import muse_bridge


class Relay:
    """置かれたレコードを控え、決めた順に状態を返す。"""
    def __init__(self, *states, **final):
        self.states, self.final, self.posted, self.paths = list(states), final, None, []

    def __call__(self, method, path, token=None, body=None, **kw):
        self.paths.append(path)
        if method == "POST":
            self.posted = body
            return {"id": "e1", "status": "pending"}
        state = self.states.pop(0) if len(self.states) > 1 else self.states[0]
        return {"id": "e1", "status": state, **(self.final if state in ("done", "failed") else {})}


class Emergency(unittest.TestCase):
    def run_main(self, relay, *argv, now=None):
        out, err = io.StringIO(), io.StringIO()
        with mock.patch.object(muse_bridge, "auth", lambda: "t"), \
                mock.patch.object(muse_bridge, "request", relay), \
                mock.patch.object(muse_bridge.time, "sleep", lambda s: None), \
                mock.patch.object(muse_bridge.time, "time", now or muse_bridge.time.time), \
                mock.patch.object(sys, "argv", ["muse_bridge.py", "emergency", *argv]), \
                contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            try:
                muse_bridge.main()
                code = 0
            except SystemExit as e:
                code = e.code
        return code, out.getvalue(), err.getvalue()

    def test_posts_to_emergency_collection_without_payload_by_default(self):
        relay = Relay("running", "done", stdout="止めました", result=json.dumps({"folded": True}))
        code, out, _ = self.run_main(relay, "emergency_stop")
        self.assertEqual(code, 0)
        self.assertEqual(relay.paths[0], "/api/collections/muse_emergency/records")
        self.assertTrue(all("muse_commands" not in p for p in relay.paths))
        self.assertEqual(relay.posted, {"action": "emergency_stop", "status": "pending", "payload": ""})
        shown = json.loads(out)
        self.assertEqual((shown["status"], shown["stdout"]), ("done", "止めました"))
        self.assertEqual(shown["result"], {"folded": True})

    def test_only_given_options_are_sent(self):
        relay = Relay("done", stdout="")
        self.run_main(relay, "log", "--id", "abc", "--max-chars", "2000", "--valid-for", "0")
        self.assertEqual(json.loads(relay.posted["payload"]),
                         {"id": "abc", "maxChars": 2000, "validForSec": 0})

    def test_failed_exits_nonzero(self):
        relay = Relay("failed", stderr="その ID の実行は見つかりませんでした")
        code, out, _ = self.run_main(relay, "job_cancel", "--id", "zzz")
        self.assertEqual(code, 1)
        self.assertEqual(json.loads(out)["status"], "failed")

    def test_job_cancel_needs_id(self):
        relay = Relay("done")
        code, _, _ = self.run_main(relay, "job_cancel")
        self.assertIn("--id", str(code))
        self.assertIsNone(relay.posted)

    def test_untouched_record_points_to_toggle_or_app(self):
        ticks = iter(range(0, 1000, 30))
        code, _, _ = self.run_main(Relay("pending"), "status", "--timeout", "60",
                                   now=lambda: next(ticks))
        self.assertIn("トグルがオフ", str(code))


if __name__ == "__main__":
    unittest.main()
