/// <reference path="../pb_data/types.d.ts" />
// PocketBase に最初からある users は、誰でも登録できる設定になっている。
// wake-muse は使わず、/api は Funnel で公開されるので、登録を閉じる。
migrate((app) => {
  let users
  try { users = app.findCollectionByNameOrId("users") } catch (_) { return }
  users.createRule = null
  app.save(users)
}, (app) => {
  let users
  try { users = app.findCollectionByNameOrId("users") } catch (_) { return }
  users.createRule = ""
  app.save(users)
})
