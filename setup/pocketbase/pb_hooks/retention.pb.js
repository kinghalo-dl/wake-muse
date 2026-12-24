/// <reference path="../pb_data/types.d.ts" />
// 中継の履歴の保持。日数と、消すかどうかは隣の retention.json で決める。
// enabled が false の間は対象の件数を pocketbase.log へ出すだけで、何も消さない。
// 終わっていない命令には触らない。
cronAdd("muse_retention", "*/10 * * * *", () => {
  const conf = JSON.parse(toString($os.readFile(`${__hooks}/retention.json`)))
  for (const key of ["record_days", "attachment_days"]) {
    // 書き間違いで全部消えないように、1日以上の数でなければ動かない
    if (typeof conf[key] !== "number" || !(conf[key] >= 1)) {
      console.log(`retention: ${key} が正しくないので何もしません`)
      return
    }
  }
  const before = (days) => new Date(Date.now() - days * 86400000).toISOString().replace("T", " ")
  const finished = "status != 'pending' && status != 'queued' && status != 'running'"
  const find = (name, extra, days) => $app.findRecordsByFilter(
    name, `${finished} && created < {:cut}${extra}`, "created", 500, 0, { cut: before(days) })

  const each = (records, work) => {
    let done = 0
    for (const r of records) {
      try { work(r); done++ } catch (e) { console.log(`retention: ${r.id} ${e}`) }
    }
    return done
  }

  // 1回500件まで。残りは次の回に回す
  const jobs = [
    ["muse_commands の記録", () => find("muse_commands", "", conf.record_days), (r) => $app.delete(r)],
    ["muse_emergency の記録", () => find("muse_emergency", "", conf.record_days), (r) => $app.delete(r)],
    ["muse_commands の添付", () => find("muse_commands", " && attachment != ''", conf.attachment_days),
      (r) => { r.set("attachment", null); $app.save(r) }],
  ]
  for (const [label, list, work] of jobs) {
    const records = list()
    if (records.length === 0) continue
    console.log(conf.enabled === true
      ? `retention: ${label}を ${each(records, work)}/${records.length} 件消しました`
      : `retention: ${label} ${records.length} 件が対象です（消していません）`)
  }
})
