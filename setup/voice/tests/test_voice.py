import json, os, sys, tempfile, unittest

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
import do, ledger as L


class Voice(unittest.TestCase):
    def setUp(self):
        self.led = L.template()
        self.tmp = tempfile.mkdtemp()
        self.path = os.path.join(self.tmp, "ledger.json")

    def test_empty_ledger_has_no_personal_values(self):
        text = json.dumps(self.led, ensure_ascii=False)
        # 配布物に誰かの環境の名前や地名が入っていないこと
        for word in ("tile", "タイル", "配信ソフト", "右モニター"):
            self.assertNotIn(word, text)
        self.assertIsNone(self.led["permission_level"])
        self.assertEqual(L.check(self.led), [])

    def test_setup_asks_at_most_five_including_permission(self):
        plan = L.setup_plan(self.led)
        self.assertLessEqual(len(plan["questions"]), 5)
        self.assertEqual(plan["questions"][0]["id"], "permission")
        self.assertEqual([c["id"] for c in plan["questions"][0]["candidates"]], [2, 3])

    def test_permission_only_2_or_3(self):
        with self.assertRaises(ValueError):
            L.set_default(self.led, "permission_level", "1")
        self.assertEqual(L.set_default(self.led, "permission_level", "3")["after"], 3)

    def test_inventory_is_candidates_not_defaults(self):
        L.ingest(self.led, {
            "apps": [{"key": "editor", "name": "Editor", "path": "C:/e.exe"}],
            "services": [{"key": "spotify", "logged_in": True}],
            "monitors": [{"key": "main", "label": "メイン", "primary": True,
                          "rect": [0, 0, 1920, 1080]}]})
        self.assertIsNone(self.led["defaults"]["music"]["service"])
        self.assertIn("editor", self.led["candidates"]["apps"])
        self.assertEqual(self.led["monitors"]["main"]["rect"], [0, 0, 1920, 1080])
        media = [q for q in L.setup_plan(self.led)["questions"] if q["id"] == "media"][0]
        self.assertEqual(media["proposal"]["music"]["id"], "spotify")

    def test_no_default_and_ambiguous_are_different(self):
        kind, r = do.plan(self.led, "media.play", ["曲"], {})
        self.assertEqual((kind, r["status"], r["data"]["choice"]),
                         ("error", "no_default", "persistent"))
        self.led["apps"] = {
            "a": {"label": "A", "aliases": ["編集"], "target": {"type": "exe", "path": "a"}},
            "b": {"label": "B", "aliases": ["編集"], "target": {"type": "exe", "path": "b"}}}
        kind, r = do.plan(self.led, "app.open", ["編集"], {})
        self.assertEqual(r["status"], "ambiguous")
        self.assertTrue(all(c["rerun"] for c in r["data"]["candidates"]))

    def test_registered_app_opens_without_work_monitor(self):
        self.led["monitors"] = {"main": {"label": "メイン", "rect": [0, 0, 10, 10]}}
        self.led["work_scope"]["monitor"] = "main"
        self.led["apps"] = {"e": {"label": "Editor", "aliases": ["編集"],
                                  "target": {"type": "exe", "path": "C:/e.exe"}}}
        kind, steps = do.plan(self.led, "app.open", ["編集"], {})
        self.assertEqual(kind, "pc")
        self.assertNotIn("monitor_rect", steps[0]["call"]["args"])

    def test_unknown_app_asks_pc_to_search(self):
        kind, steps = do.plan(self.led, "app.open", ["電卓"], {})
        self.assertEqual(steps[0]["call"]["args"]["query"], "電卓")

    def test_window_close_needs_confirm(self):
        kind, r = do.plan(self.led, "window.close", ["文書"], {})
        self.assertEqual(r["status"], "needs_confirm")
        kind, steps = do.plan(self.led, "window.close", ["文書"], {"yes": True})
        self.assertEqual(steps[0]["call"]["args"]["force"], False)

    def test_default_change_and_undo(self):
        L.set_default(self.led, "defaults.music.service", "ようつべ")
        L.set_default(self.led, "defaults.music.service", "スポティフィ")
        self.assertEqual(self.led["defaults"]["music"]["service"], "spotify")
        L.undo_default(self.led)
        self.assertEqual(self.led["defaults"]["music"]["service"], "youtube")

    def test_one_off_suggests_after_three_days_spread(self):
        L.set_default(self.led, "defaults.music.service", "spotify")
        r = None
        for day in ("2026-12-01T00:00:00+00:00", "2026-12-01T12:00:00+00:00",
                    "2026-12-03T00:00:00+00:00"):
            r = L.note_correction(self.led, "defaults.music.service", "youtube", at=day)
        self.assertIn("suggest", r)

    def test_youtube_tiers(self):
        base = {"channel": "x", "sec": 240}
        self.assertEqual(do._tier({**base, "title": "曲【公式】"}, "誰か 曲"), 0)
        self.assertEqual(do._tier({**base, "title": "曲 ライブ"}, "誰か 曲"), 2)
        self.assertEqual(do._tier({**base, "title": "曲 ライブ"}, "誰か 曲 ライブ"), 0)
        self.assertEqual(do._tier({**base, "title": "曲 歌ってみた"}, "誰か 曲"), 3)

    def test_payload_meta_and_steps(self):
        steps = [do.step("media.stop", "media.stop")]
        p = do.payload_for(steps, "media.stop")
        self.assertEqual(p["meta"]["lane"], "verb")
        self.assertEqual(p["meta"]["valid_for_sec"], 90)
        self.assertEqual(p["meta"]["priority"], 200)

    def test_shortcut_rejects_shell_step(self):
        r, _ = do.do_local(self.led, "shortcut.save",
                           {"args": ["x"], "opt": {"steps": ["shell rm"]}}, self.path)
        self.assertEqual(r["status"], "bad_args")

    def test_remember_resolved_app(self):
        steps = [do.step("app.open", "app.open", {"query": "電卓"},
                         meta={"query": "電卓", "alias_used": "電卓"})]
        results = [{"ok": True, "data": {"resolved_entry": {
            "key": "calculator", "label": "Calculator",
            "target": {"type": "aumid", "app_id": "x!App"}}}}]
        self.assertTrue(do.remember(self.led, steps, results))
        self.assertIn("電卓", self.led["apps"]["calculator"]["aliases"])


    def test_blocked_say_splits_scope_denial(self):
        scope = do._blocked_say("scope_denied: 「触ってよい範囲」の外です。\n詳細")
        self.assertIn("触ってよい範囲", scope)
        self.assertIn("設定", scope)
        self.assertNotIn("トグル", scope)
        self.assertNotIn("権限レベル", scope)
        # 範囲以外の blocked は従来の案内のまま
        self.assertIn("トグル", do._blocked_say("elevate is not allowed"))
        self.assertIn("トグル", do._blocked_say(None))

    def test_status_say_does_not_call_redacted_values_absent(self):
        s = do.step("status", "status")
        say = do.say_for(s, {"data": {
            "foreground": {"title": "編集ソフト"}, "media": None, "volume": None,
            "scope_redacted": [{"category": "media"}, {"category": "volume"}]}})
        self.assertIn("再生は範囲の外", say)
        self.assertIn("音量は範囲の外", say)
        self.assertNotIn("何も鳴っていません", say)
        # 印が無ければ今までどおり
        plain = do.say_for(s, {"data": {"foreground": {"title": "編集ソフト"},
                                        "media": None, "volume": 45}})
        self.assertIn("何も鳴っていません", plain)
        self.assertIn("音量45%", plain)

    def test_success_say_is_one_short_sentence(self):
        # 2026-12-20 作者決定。成功した回は「〇〇しました。」だけで、
        # 画面から拾った題名も検証の但し書きも入れない。〇〇は頼まれた
        # 用事の言い方。理由を言うのは、できなかったときと取り違えの
        # 可能性があるときだけ
        s = do.step("url.open", "url.open", meta={"url": "https://example.com/x"})
        ok = do.say_for(s, {"data": {"title": "無題 - Google Chrome", "verified": True,
                                     "window": {"hwnd": 3}}})
        self.assertEqual(ok, "開きました。")
        s2 = do.step("url.open", "url.open",
                     meta={"url": "https://www.youtube.com/", "label": "YouTube"})
        self.assertEqual(do.say_for(s2, {"data": {"title": "YouTube - Chrome",
                                                  "verified": True}}),
                         "YouTubeを開きました。")
        # 窓が見つからなかった回に前面の名前を開いたことにしない
        say = do.say_for(s, {"data": {"title": None, "verified": False,
                                      "foreground": {"title": "Streamlabs Desktop"}},
                             "degraded": ["open_unverified"]})
        self.assertNotIn("Streamlabs", say)
        self.assertIn("窓が見つかりませんでした", say)
        # 特定はできたが前に出せなかった回は分ける
        denied = do.say_for(s, {"data": {"verified": False, "window": {"hwnd": 3}},
                                "degraded": ["foreground_denied"]})
        self.assertEqual(denied, "開きましたが、前に出せませんでした。")

        cases = [
            ("media.stop", {"title": "曲"}, "止めました。"),
            ("media.resume", {"title": "曲"}, "再生しました。"),
            ("media.next", {"title": "次の曲"}, "次の曲にしました。"),
            ("media.prev", {"title": "前の曲"}, "前の曲に戻しました。"),
            ("volume.up", {"volume_after": 80}, "音量を上げました。"),
            ("volume.set", {"volume_after": 30}, "音量を30%にしました。"),
            ("volume.mute", {"muted": True}, "音を消しました。"),
            ("window.close", {"closed": True, "title": "文書"}, "閉じました。"),
            ("memo.add", {}, "メモしました。"),
        ]
        for verb, data, expected in cases:
            self.assertEqual(do.say_for(do.step(verb, verb), {"data": data}), expected, verb)
        # 情報系は答えが用事
        self.assertEqual(do.say_for(do.step("volume.get", "volume.get"),
                                    {"data": {"volume": 76}}), "音量は76%です。")

        app = do.step("app.open", "app.open", meta={"label": "Premiere Pro",
                                                    "alias_used": "プレミア"})
        self.assertEqual(do.say_for(app, {"data": {"verified": True, "title": "プロジェクト"}}),
                         "プレミアを開きました。")
        self.assertEqual(do.say_for(app, {"data": {"verified": True, "already_running": True}}),
                         "プレミアを前に出しました。")
        self.assertIn("前に出せませんでした",
                      do.say_for(app, {"data": {"verified": False, "already_running": True}}))

        def play(pick, picked="x", request="ブルーハーツ 情熱の薔薇"):
            st = do.step("media.play", "url.open",
                         meta={"picked": picked, "pick": pick, "request": request,
                               "group": "music", "url": "https://y/"})
            return do.say_for(st, {"data": {"verified": True, "title": "画面の題名"}})
        # 公式は明確な一致。頼まれた言葉だけで済む
        self.assertEqual(play({"why": "公式", "title": "情熱の薔薇【公式】",
                               "channel": "公式", "uncertain": None}),
                         "ブルーハーツ 情熱の薔薇をかけました。")
        # 公式が無かった回は、取り違えに気づけるように一言添える
        note = play({"why": "素の音源らしい先頭", "title": "情熱の薔薇",
                     "channel": "転載", "uncertain": "not_official"})
        self.assertIn("公式が見つからなかったので", note)
        self.assertIn("情熱の薔薇", note)
        self.assertIn("検索結果まで", play({}, picked=None))

        focus = do.step("window.focus", "window.focus", meta={"query": "文書"})
        self.assertEqual(do.say_for(focus, {"data": {"verified": False},
                                            "degraded": ["foreground_denied"]}),
                         "前に出せませんでした。")
        stop = do.step("media.stop", "media.stop")
        self.assertIn("分かりませんでした",
                      do.say_for(stop, {"data": {"title": "曲"},
                                        "degraded": ["result_unverified"]}))

    def test_report_needed_rides_the_payload(self):
        # アプリは命令で始まった通話を一言のあとで閉じる。伝える分が
        # ある回は手元が知らせないと、アプリには分からない
        plain = do.step("url.open", "url.open", meta={"url": "https://e/"})
        self.assertFalse(do.payload_for([plain], "url.open")["meta"]["report_needed"])
        unsure = do.step("media.play", "url.open", meta={"report_needed": True})
        self.assertTrue(do.payload_for([unsure], "media.play")["meta"]["report_needed"])
        self.assertTrue(do.payload_for([plain], "url.open",
                                       {"one_off": True})["meta"]["report_needed"])

if __name__ == "__main__":
    unittest.main()
