import os, re, sys, tempfile, unittest
from unittest import mock

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
import do, ledger as L


class Custom(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.opt = {"ledger": os.path.join(self.tmp, "ledger.json")}
        p = mock.patch.object(do, "CUSTOM_DIR", self.tmp)
        p.start()
        self.addCleanup(p.stop)

    def put(self, name, body):
        with open(os.path.join(self.tmp, name + ".py"), "w", encoding="utf-8") as f:
            f.write(body)

    def sent(self, results=None):
        """PC へ送る所だけ差し替えて、送った動詞を覚える。"""
        calls = []

        def fake(verb, steps, opt):
            calls.append([(s["call"]["verb"], s["call"]["args"]) for s in steps])
            return {"_results": results or [{"ok": True, "data": {}} for _ in steps], "_ms": 1}
        p = mock.patch.object(do, "send", fake)
        p.start()
        self.addCleanup(p.stop)
        return calls

    def test_readme_examples_work(self):
        with open(os.path.join(HERE, "custom", "README.md"), encoding="utf-8") as f:
            dice, focus = re.findall(r"```python\n(.*?)```", f.read(), re.S)
        self.put("dice", dice)
        self.put("focus", focus)
        self.assertEqual(do.run("custom.dice", ["1"], self.opt)["say"], "1が出ました。")
        calls = self.sent()
        r = do.run("custom.focus", [], self.opt)
        self.assertEqual((r["ok"], r["say"]), (True, "集中モードにしました。"))
        self.assertEqual(calls, [[("media.stop", {}), ("volume.set", {"value": 10})]])

    def test_arguments_are_not_eaten(self):
        self.put("echo", "import sys\nprint('|'.join(sys.argv[1:]))\n")
        args, opt = do.parse_for("custom.echo", ["7:00", "--label", "朝", "--say"])
        self.assertTrue(opt["say_only"])
        r = do.run("custom.echo", args, {**self.opt, **opt})
        self.assertEqual(r["say"], "7:00|--label|朝")

    def test_failures_are_reported(self):
        self.put("broken", "raise SystemExit('だめ')\n")
        self.put("no", "print('{\"ok\": false, \"say\": \"無理でした。\"}')\n")
        self.put("shell", "print('{\"steps\": [\"shell rm\"]}')\n")
        self.put("loop", "print('{\"steps\": [\"custom.loop\"]}')\n")
        self.assertIn("だめ", do.run("custom.broken", [], self.opt)["error"]["message"])
        self.assertEqual(do.run("custom.no", [], self.opt)["say"], "無理でした。")
        for name in ("shell", "loop"):
            self.assertEqual(do.run("custom." + name, [], self.opt)["status"], "bad_args", name)
        self.assertEqual(do.run("custom.missing", [], self.opt)["status"], "not_found")

    def test_timeout_and_background_child(self):
        self.put("slow", "import time\ntime.sleep(30)\n")
        self.put("alarm", "import subprocess, sys\nsubprocess.Popen([sys.executable, '-c', "
                          "'import time; time.sleep(4)'])\nprint('かけました。')\n")
        with mock.patch.object(do, "CUSTOM_TIMEOUT", 2):
            self.assertEqual(do.run("custom.slow", [], self.opt)["status"], "timeout")
            # 出力を引き継いだ子が残っていても、本体が終われば返る
            self.assertEqual(do.run("custom.alarm", [], self.opt)["say"], "かけました。")

    def test_program_say_does_not_hide_pc_failure(self):
        self.put("two", "print('{\"say\": \"全部できました。\", \"steps\": [\"media.stop\", \"volume.up\"]}')\n")
        self.sent([{"ok": False, "error": {"code": "no_session", "message": "x"}},
                   {"ok": True, "data": {}}])
        self.assertNotEqual(do.run("custom.two", [], self.opt)["say"], "全部できました。")

    def test_names_stay_inside_the_folder(self):
        self.put("_helper", "")
        for verb in ("custom.../do", "custom.a/b", "custom.a\\b", "custom._helper", "custom."):
            self.assertIsNone(do.custom_path(verb), verb)

    def test_list_and_shortcut(self):
        self.put("hello", '"""挨拶する。引数なし"""\nprint("どうも。")\n')
        self.put("_helper", "")
        self.assertEqual(do.run("custom.list", [], self.opt)["data"]["custom"],
                         [{"verb": "custom.hello", "about": "挨拶する。引数なし"}])
        r = do.run("shortcut.save", ["挨拶"], {**self.opt, "phrases": ["挨拶して"],
                                               "steps": ["custom.hello"]})
        self.assertTrue(r["ok"])
        self.assertEqual(do.run("shortcut.run", ["挨拶して"], self.opt)["say"], "どうも。")

    def test_dry_run_does_not_execute(self):
        flag = os.path.join(self.tmp, "ran")
        self.put("touch", f"open({flag!r}, 'w').close()\n")
        do.run("custom.touch", [], {**self.opt, "dry_run": True})
        self.assertFalse(os.path.exists(flag))


if __name__ == "__main__":
    unittest.main()
