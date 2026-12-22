import json, os, sys, tempfile, unittest
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import do, endpointing as EP, ledger as L


# 言い終わり待ちのテスト。式と語尾は同じで、
# 違うのは送信経路（生のシェルではなくアプリ側の動詞）と、こちらには
# 無音で切る消費者が居ること。だから「まだ効かない」のテストは落ちて、
# 代わりに verb の中身、置けなかったときの sync、今の値を聞く形が入る。

class Tail(unittest.TestCase):
    def test_strong(self):
        self.assertEqual(EP.classify_tail("字幕 な ん だ けど")[0], "strong")
        self.assertEqual(EP.classify_tail("大会 と 重なる から")[0], "strong")
        self.assertEqual(EP.classify_tail("さっき の 動画 は")[0], "strong")

    def test_te_is_not_strong(self):
        # 「音楽を止めて」は言い切り。短い発話では弱い合図も数えない
        self.assertEqual(EP.classify_tail("音楽 を 止め て")[0], "weak")
        self.assertEqual(EP.wait_ms(1.5, "音楽 を 止め て")[0], 600)
        self.assertGreater(EP.wait_ms(9.0, "考え て おい て")[0], 1100)

    def test_question_is_neutral(self):
        self.assertEqual(EP.classify_tail("どう なった か わかる")[0], "neutral")

    def test_longer_speech_waits_longer(self):
        a, b, c = (EP.wait_ms(s, "わかる")[0] for s in (1.5, 5.0, 9.0))
        self.assertLess(a, b); self.assertLess(b, c)

    def test_clamp(self):
        self.assertLessEqual(EP.wait_ms(30, "から", {"scale": 1.8})[0], 2600)
        self.assertGreaterEqual(EP.wait_ms(1, "ください", {"scale": 0.6})[0], 450)

    def test_numbers_match_the_csharp_tests(self):
        # tests/VoiceVerbs.Tests の EndpointingMatchesPython と同じ期待値。
        # 式が2か所にある以上、片方だけ直して食い違うのが一番困る
        for sec, text, ms in ((1.5, "ミューズ 音楽 を 止め て", 600),
                              (5.2, "どう なった か わかる", 950),
                              (3.3, "さっき の 動画 の 字幕 な ん だ けど", 1850),
                              (9.1, "週末 は 大会 と 重なる から", 2100),
                              (11.5, "考え て おい て", 1550),
                              (2.0, "音楽 を 止めて ください", 500),
                              (6.0, "えっと", 1650), (1.5, "", 600)):
            self.assertEqual(EP.wait_ms(sec, text)[0], ms, text)


class FakePc:
    """アプリ側の動詞 voice.wait の偽物。config が来たら覚え、無ければ
    今の値を返す。落ちている状態も作れます。"""

    def __init__(self):
        self.config = None
        self.down = False
        self.calls = []

    def __call__(self, verb, steps, opt):
        self.calls.append((verb, steps))
        if self.down:
            return do.fail(verb, "timeout", "中継に届きませんでした")
        args = steps[0]["call"]["args"]
        if args.get("config"):
            self.config = args["config"]
        cfg = self.config or EP.render_config(1.0)
        return {"_ms": 12, "_results": [{"ok": True, "verb": "voice.wait",
                                         "degraded": [], "data": {
            "written": bool(args.get("config")), "scale": cfg["scale"],
            "wait_ms_examples": do._wait_examples(cfg),
            "config_exists": self.config is not None,
            "path": "C:/voice/endpointing.json"}}]}


class Verb(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.path = os.path.join(self.tmp, "ledger.json")
        self.pc = FakePc()
        self.real_send, do.send = do.send, self.pc

    def tearDown(self):
        do.send = self.real_send

    def ledger(self, scale=1.0):
        led = L.template()
        led["defaults"]["voice"]["wait_scale"] = scale
        L.save(led, self.path)
        return led

    def run_wait(self, *args, **opt):
        return do.run("voice.wait", list(args), {"ledger": self.path, **opt})

    def saved_scale(self):
        with open(self.path, encoding="utf-8") as f:
            return json.load(f)["defaults"]["voice"]["wait_scale"]

    def test_relative_steps(self):
        self.ledger()
        self.assertEqual(self.run_wait("もっと待って")["data"]["scale"], 1.25)
        self.assertEqual(self.run_wait("もっと待って")["data"]["scale"], 1.562)
        self.assertEqual(self.run_wait("もっと早く送って")["data"]["scale"], 1.25)
        self.assertEqual(self.run_wait("もっと早く送って")["data"]["scale"], 1.0)
        self.assertEqual(self.run_wait("途中で切れる")["data"]["scale"], 1.25)
        self.assertEqual(self.saved_scale(), 1.25)

    def test_presets_numeric_and_caps(self):
        self.ledger(1.5)
        self.assertEqual(self.run_wait("ふつう")["data"]["scale"], 1.0)
        self.assertEqual(self.run_wait("1.5倍")["data"]["scale"], 1.5)
        self.assertEqual(self.run_wait("3")["data"]["scale"], 1.8)
        r = self.run_wait("もっと待って")
        self.assertEqual((r["data"]["scale"], r["data"]["changed"]), (1.8, False))
        self.assertIn("これ以上は長くできません", r["say"])
        self.assertEqual(self.run_wait("0.1")["data"]["scale"], 0.6)
        r = self.run_wait("もっと早く送って")
        self.assertEqual((r["data"]["scale"], r["data"]["changed"]), (0.6, False))
        self.assertIn("これ以上は短くできません", r["say"])

    def test_it_sends_a_verb_not_a_shell(self):
        # この道具が PC へ送るのは kind="verb" だけ。パスも渡さない
        self.ledger()
        r = self.run_wait("もっと待って")
        verb, steps = self.pc.calls[-1]
        self.assertEqual((verb, steps[0]["call"]["verb"]), ("voice.wait", "voice.wait"))
        args = steps[0]["call"]["args"]
        self.assertEqual(list(args), ["config"])
        self.assertEqual(args["config"]["scale"], 1.25)
        self.assertEqual(args["config"]["base_short_ms"], 600)
        self.assertIn("tails", args["config"])
        self.assertEqual(r["transport"], "verb")
        self.assertEqual(r["data"]["wait_ms_examples"]["短い命令"], 750)
        self.assertEqual(r["say"], "もう少し長く待つ設定にしました。")
        self.assertNotIn("powershell", r["data"])

    def test_dry_run_sends_nothing_and_saves_nothing(self):
        self.ledger()
        r = self.run_wait("もっと待って", dry_run=True)
        self.assertEqual(self.pc.calls, [])
        self.assertEqual(self.saved_scale(), 1.0)
        self.assertEqual(r["data"]["kind"], "verb")
        self.assertEqual(r["data"]["payload"]["args"]["config"]["scale"], 1.25)

    def test_unreachable_keeps_the_ledger_and_sync_places_it(self):
        self.ledger()
        self.pc.down = True
        r = self.run_wait("もっと待って")
        self.assertFalse(r["ok"])
        self.assertEqual(self.saved_scale(), 1.25)   # 台帳は先に残る
        self.assertIn("voice.wait sync", r["data"]["sync"])
        self.pc.down = False
        r = self.run_wait("sync")
        self.assertTrue(r["ok"])
        self.assertEqual((r["data"]["scale"], r["data"]["changed"]), (1.25, False))
        self.assertEqual(self.pc.config["scale"], 1.25)

    def test_no_arguments_still_means_sync(self):
        self.ledger(1.25)
        r = self.run_wait()
        self.assertEqual(self.pc.config["scale"], 1.25)
        self.assertIn("置き直しました", r["say"])

    def test_current_value(self):
        self.ledger(1.25)
        self.pc.config = EP.render_config(1.25)
        r = self.run_wait("今は？")
        self.assertEqual(r["data"]["scale"], 1.25)
        self.assertEqual(r["data"]["wait_ms_examples"]["短い命令"], 750)
        self.assertEqual(r["data"]["wait_ms_examples"]["けどで止まる"], 2312)
        self.assertTrue(r["data"]["in_sync"])
        self.assertEqual(self.pc.calls[-1][1][0]["call"]["args"], {})  # 問い合わせは書かない
        self.assertIn("0.75秒", r["say"])

    def test_current_value_says_when_the_pc_is_behind(self):
        self.ledger(1.25)   # PC 側にはまだ何も置いていない
        r = self.run_wait("今いくつ")
        self.assertFalse(r["data"]["in_sync"])
        self.assertIn("voice.wait sync", r["data"]["sync"])
        self.pc.down = True
        r = do.run("voice.wait", [], {"ledger": self.path, "get": True})
        self.assertTrue(r["ok"])              # 台帳の答えは返す
        self.assertEqual(r["data"]["scale"], 1.25)
        self.assertIsNone(r["data"]["in_sync"])
        self.assertIn("確かめられていません", r["say"])

    def test_old_ledger_without_voice_still_works(self):
        led = L.template()
        del led["defaults"]["voice"]
        L.save(led, self.path)
        self.assertEqual(self.run_wait("もっと待って")["data"]["scale"], 1.25)
        self.assertEqual(self.saved_scale(), 1.25)

    def test_bad_wording_asks_again(self):
        self.ledger()
        r = self.run_wait("いい感じに")
        self.assertEqual(r["status"], "bad_args")
        self.assertEqual(self.pc.calls, [])

    def test_default_set_also_works_and_points_at_sync(self):
        self.ledger()
        r = do.run("default.set", ["言い終わりの待ち", "ゆっくり"], {"ledger": self.path})
        self.assertEqual(r["data"]["after"], 1.35)
        self.assertIn("voice.wait sync", r["data"]["sync"])
        r = do.run("default.undo", [], {"ledger": self.path})
        self.assertEqual(r["data"]["after"], 1.0)
        self.assertIn("voice.wait sync", r["data"]["sync"])
        self.assertEqual(L.resolve_field("voice.wait"), "defaults.voice.wait_scale")
        self.assertEqual(L.value_label(L.template(), "defaults.voice.wait_scale", 1.0), "ふつう")


if __name__ == "__main__":
    unittest.main()
