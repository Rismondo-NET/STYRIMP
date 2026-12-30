import assert from "node:assert/strict"
import test from "node:test"
import { loginErrorMessage } from "./login-errors.ts"

test("a login page without an error code shows no message", () => {
  assert.equal(loginErrorMessage(undefined), null)
  assert.equal(loginErrorMessage(""), null)
})

test("a known code keeps its own message", () => {
  assert.match(loginErrorMessage("AccessDenied"), /denied/)
})

test("an unknown code gets a message with the next step and never echoes the code", () => {
  for (const code of ["OAuthCallbackError", "Callback", "<script>x</script>", "constructor", "toString", "__proto__", "hasOwnProperty"]) {
    const message = loginErrorMessage(code)
    assert.equal(typeof message, "string")
    assert.match(message, /try again/)
    assert.match(message, /administrator/)
    assert.ok(!message.includes(code))
  }
})

test("a refused staff sign-in says what to change, on the staff page only", () => {
  assert.match(loginErrorMessage("StaffMembership", true), /optional claim acct once to Access tokens/)
  assert.match(loginErrorMessage("StaffGuest", true), /member of the partner directory/)
  assert.match(loginErrorMessage("StaffAccess", true), /Users and groups/)
  for (const code of ["StaffMembership", "StaffGuest", "StaffAccess"])
    assert.equal(loginErrorMessage(code), loginErrorMessage("Callback"))
})
