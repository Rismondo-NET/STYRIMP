import test from "node:test"
import assert from "node:assert/strict"
import { brandValues, brandError, logoSize, formValues, needsNewPassword, notificationPath, recipientError, serverError, mailBlocker } from "./notifications.ts"
import { isSilencedPath, canProxySilenced, notificationLimit, canProxyNotifications, isNotificationPath } from "./notification-access.ts"
import { buildCommands } from "./navigation.ts"
import { activityHref } from "./activity.ts"

const admin = { variant: "admin", roles: ["Partner.Admin"] }
const origin = "https://console.example.test"
const request = { url: origin + notificationPath, headers: new Headers({ host: "console.example.test", origin }) }

test("only partner administrators see the notification command, activity link or proxy response", () => {
  for (const role of ["Partner.Admin", "Partner.DeviceOperator", "Customer.Admin", "partner.admin"]) {
    const input = { ...admin, roles: [role] }
    const href = role === "Partner.Admin" ? "/msp/settings/notifications" : undefined
    assert.equal(buildCommands(input).find(command => command.label === "Notifications")?.href, href)
    assert.equal(activityHref(input, { destination: "notifications" }), href)
    for (const method of ["GET", "POST"]) assert.equal(canProxyNotifications(request, method, input.roles), Boolean(href))
  }
})

test("the proxy covers the settings and test URLs and requires an exact origin for both writes", () => {
  for (const path of ["/api/v1/admin/webhooks", "/api/v1/admin/webhooks/id/rotate", notificationPath, notificationPath + "/test", notificationPath + "/license-reminders/customer/subscription", notificationPath + "/preview", notificationPath + "/branding", "/api/v1/admin/NOTIFICATIONS/test?x=1", "/api/v1/admin/%6eotifications"]) {
    const url = origin + path
    assert.ok(isNotificationPath(url))
    assert.ok(canProxyNotifications({ ...request, url }, "POST", admin.roles))
    for (const extra of [{}, { origin: "https://other.example.test" }, { origin, "sec-fetch-site": "cross-site" }]) {
      const headers = new Headers({ host: "console.example.test", ...extra })
      assert.equal(canProxyNotifications({ headers, url }, "POST", admin.roles), false)
    }
  }
  assert.equal(isNotificationPath(origin + "/api/v1/admin/billing/settings"), false)
})

test("recipients are single addresses, unique ignoring case and capped at 20", () => {
  assert.equal(recipientError("orders+team@example.test", []), "")
  for (const value of ["", "invalid", "a@b", "orders..team@example.test", "a@example.test,b@example.test", "a@example.test\r\nBcc: other@example.test"])
    assert.ok(recipientError(value, []))
  assert.ok(recipientError("Orders@example.test", ["orders@example.test"]))
  assert.ok(recipientError("new@example.test", Array.from({ length: 20 }, (_, i) => `user${i}@example.test`)))
})

test("server settings never include a password and sign-in requires STARTTLS", () => {
  const values = formValues({ host: "smtp.example.test", from: "mail@example.test", port: 587, security: "starttls",
    username: "staff", passwordPresent: true, password: "fixture", recipients: [], enabled: false })
  assert.equal(Object.keys(values).some(key => key.includes("password")), false)
  assert.equal(serverError(values), "")
  assert.ok(serverError({ ...values, port: 0 }))
  assert.ok(serverError({ ...values, from: "" }))
  assert.ok(serverError({ ...values, host: "https://smtp.example.test" }))
  assert.match(serverError({ ...values, security: "none" }), /STARTTLS/)
  const saved = { ...values, passwordPresent: true }
  for (const fields of [{ port: 2525 }, { host: "other.example.test" }, { username: "other" }, { security: "none" }])
    assert.ok(needsNewPassword(saved, { ...values, ...fields }))
  assert.equal(needsNewPassword(saved, { ...values, enabled: true, recipients: ["team@example.test"] }), false)
})

test("saved delivery blockers precede mail server readiness and tests", () => {
  const values = { enabled: false, recipients: [], configured: false, setupMessage: "Set up SMTP.", jobsEnabled: false }
  assert.match(mailBlocker(values), /off/)
  values.enabled = true
  assert.match(mailBlocker(values), /recipients/)
  values.recipients = ["team@example.test"]
  assert.equal(mailBlocker(values), values.setupMessage)
  values.configured = true
  assert.match(mailBlocker(values), /Background jobs/)
  values.jobsEnabled = true
  assert.equal(mailBlocker(values), null)
})

test("only branding and its sandbox preview allow a base64 PNG larger than the normal settings body", () => {
  for (const suffix of ["/branding", "/preview", "/%62randing", "/PREVIEW/"]) {
    assert.equal(notificationLimit(origin + notificationPath + suffix), 384 * 1024)
  }
  for (const suffix of ["", "/test", "/preview/test"]) assert.equal(notificationLimit(origin + notificationPath + suffix), 32768)
  assert.equal(notificationLimit(origin + "/api/v1/attention/silenced"), 0)
})

test("personal alert changes need a same-origin request for PUT and DELETE", () => {
  const url = origin + "/api/v1/attention/%73ilenced"
  assert.equal(isSilencedPath(url), true)
  assert.equal(isSilencedPath(origin + "/api/v1/admin/attention"), false)
  assert.equal(canProxySilenced({ ...request, url }, "GET"), true)
  assert.equal(canProxySilenced({ ...request, url }, "POST"), false)
  for (const method of ["PUT", "DELETE"]) {
    assert.ok(canProxySilenced({ ...request, url }, method))
    for (const extra of [{}, { origin: "https://other.example.test" }, { origin, "sec-fetch-site": "cross-site" }])
      assert.equal(canProxySilenced({ url, headers: new Headers({ host: "console.example.test", ...extra }) }, method), false)
  }
})

test("email branding sends no server credentials and customer-only delivery needs no staff recipients", () => {
  const settings = { enabled: false, recipients: [], customerEnabled: true, configured: true, jobsEnabled: true,
    brandColor: "#abcDEF", brandName: "Example", brandFooter: "Contact us", password: "fixture", logoPresent: true }
  assert.equal(mailBlocker(settings), null)
  const brand = brandValues(settings)
  assert.deepEqual(Object.keys(brand), ["customerEnabled", "brandName", "brandColor", "brandFooter"])
  assert.equal(brandError(brand), "")
  for (const change of [{ brandName: "x".repeat(61) }, { brandFooter: "a\tb" }, { brandFooter: "x".repeat(301) },
    { brandColor: "#abcd" }, { brandColor: "red" }]) assert.ok(brandError({ ...brand, ...change }))
  assert.deepEqual(logoSize(2400, 400), [1200, 200])
  assert.deepEqual(logoSize(800, 1600), [200, 400])
  assert.deepEqual(logoSize(80, 60), [80, 60])
})

test("license reminders default off and the lead stays inside the planning window", () => {
  const values = formValues({ enabled: true, recipients: [], host: "", from: "", username: "", port: 587, security: "starttls" })
  assert.equal(values.renewalReminders, false)
  assert.equal(values.returnWindowReminders, false)
  assert.equal(values.renewalLeadDays, 30)
  for (const days of [0, 7, 8.5, 61, NaN]) assert.match(serverError({ ...values, renewalLeadDays: days }), /8 to 60/)
  for (const days of [8, 30, 60]) {
    const changed = { ...values, renewalLeadDays: days, renewalReminders: true, returnWindowReminders: true }
    assert.deepEqual(formValues(changed), changed)
    assert.equal(serverError(changed), "")
  }
})
