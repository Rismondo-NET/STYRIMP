import assert from "node:assert/strict"
import test from "node:test"
import { platformPath } from "./proxy-path.ts"

test("decoded path parameters stay single segments and the query stays separate", () => {
  for (const value of [".", "..", "a/b", "a\\b"]) assert.equal(platformPath(["customers", value]), null)
  assert.equal(platformPath(["customers", "a.b #?%é", "A:B"]), "/api/v1/customers/a.b%20%23%3F%25%C3%A9/A%3AB")
})

test("only dedicated routes handle protected resources, regardless of case", () => {
  for (const path of ["BILLING/uploads", "Updates/check", "certificate/Credentials", "CLIENT-SECRETS", "Customers/verify", "customers/id/REACTIVATE"]) {
    assert.equal(platformPath(["admin", ...path.split("/")]), null)
  }
  assert.equal(platformPath(["admin", "client-secrets", "key", "expiry"]), "/api/v1/admin/client-secrets/key/expiry")
})
