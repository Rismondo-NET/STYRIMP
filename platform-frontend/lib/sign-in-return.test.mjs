import assert from "node:assert/strict"
import test from "node:test"
import { authDestination, completionAddress, loginAddress, returnAddress } from "./sign-in-return.ts"
import { signInEnded, watchesSignIn } from "./session-ended.ts"

test("bookmarks keep the literal query on their own side through Auth.js", () => {
  const origin = "https://portal.example.test"
  for (const [side, path] of [["admin", "/msp/customers/partner-center?customerId=a%26b"], ["customer", "/orders?requestId=one&tab=two"]]) {
    const other = side === "admin" ? "customer" : "admin"
    assert.equal(returnAddress(path, side), path)
    assert.equal(returnAddress(path, other), undefined)
    const login = new URL(loginAddress(side, path), origin)
    const callback = completionAddress(side, login.searchParams.get("returnTo"))
    for (const url of [callback, origin + callback]) {
      assert.equal(authDestination(origin, url, "shared"), callback)
      assert.equal(authDestination(origin, url, "guest"), side === "admin" ? "/signed-in" : callback)
    }
    assert.equal(authDestination(origin, origin + path, "organisation"), side === "customer" ? path : "/dashboard")
  }
})

test("only navigation destinations with bounded, non-sensitive queries survive", () => {
  for (const value of [null, [], ["/orders"], "/msp/login", "/login", "/legal", "/preview/dashboard", "/signed-in",
    "/api/me", "/msp/unknown", "/msp/settings/../orders", "/admin/orders", "https://other.example/orders",
    "//other.example/orders", "/%2fother.example", "/\\other.example", "https://user@other.example", "/orders#fragment",
    ...["code=abc", "%63ode=abc", "access_token=x", "idToken=x", "x=1&refresh_token=2", "x=1%26code=abc",
      "x=//example.test", "x=https%3A%2F%2Fexample.test", "x=%252f%252f", "x=%5c", "x=%0d", "x=\n", "x=\u2028", "x=\u202e", "x=ä", "x=%7F",
      "x=%23foo", "x=%", "x=" + "a".repeat(1024)].map(query => "/orders?" + query)]) {
    for (const side of ["admin", "customer"]) assert.equal(returnAddress(value, side), undefined, String(value))
  }
})

test("only data requests are watched, and General keeps its own handling while addresses change", () => {
  for (const path of ["/api/me", "/api/v1/admin/orders", "/api/admin/customers"]) assert.equal(watchesSignIn(path), true)
  for (const path of ["/api/auth/session", "/api/customer-auth/csrf", "/api/me/other", "/login"]) assert.equal(watchesSignIn(path), false)
  assert.equal(watchesSignIn("/api/v1/admin/general"), false)
  assert.equal(watchesSignIn("/api/v1/admin/general", "PUT"), true)
})

test("recognise login responses without disrupting downloads, empty writes or permission errors", () => {
  for (const response of [new Response(null, { status: 401 }), Response.redirect("https://example.test"),
    new Response("login", { headers: { "content-type": "text/html" } }), new Response("not JSON")])
    assert.equal(signInEnded(response), true)
  for (const response of [Response.json([]), new Response(null, { status: 204 }), new Response(new ArrayBuffer(0), { status: 202 }), new Response(null, { status: 403 }),
    ...["text/csv", "application/pdf", "application/problem+json"].map(type => new Response("body", { headers: { "content-type": type } }))])
    assert.equal(signInEnded(response), false)
})
