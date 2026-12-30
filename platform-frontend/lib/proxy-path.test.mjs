import assert from "node:assert/strict"
import test from "node:test"
import { isAccountingSettingsPath, isCustomerTagsPath, isFavouritesPath, platformPath } from "./proxy-path.ts"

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

test("the accounting PUT allowance covers settings and customer links only", () => {
  for (const suffix of ["", "/customers/one"]) assert.ok(isAccountingSettingsPath("/api/v1/admin/accounting" + suffix))
  for (const path of ["admin/accounting/check", "admin/accounting/customers/one/two", "customers/one/accounting/invoices"])
    assert.equal(isAccountingSettingsPath("/api/v1/" + path), false)
})

test("only the favourites of one customer take part in the open PUT route", () => {
  for (const path of ["/api/v1/customers/c1/licenses/favourites", "/api/v1/admin/customers/c1/licenses/favourites?x=1", "/API/v1/Customers/c1/Licenses/Favourites/"])
    assert.ok(isFavouritesPath(path), path)
  for (const path of ["/api/v1/customers/c1/licenses/favourites/other", "/api/v1/customers/licenses/favourites", "/api/v1/customers/a/b/licenses/favourites",
    "/api/v1/admin/licenses/favourites", "/api/v1/customers/c1/licenses/actions"])
    assert.ok(!isFavouritesPath(path), path)
})

test("only the tags of one customer take part in the open PUT route for staff", () => {
  for (const path of ["/api/v1/admin/customers/c1/tags", "/API/v1/Admin/Customers/c1/Tags/", "/api/v1/admin/customers/c1/tags?x=1"]) assert.ok(isCustomerTagsPath(path), path)
  for (const path of ["/api/v1/admin/customers/tags", "/api/v1/customers/c1/tags", "/api/v1/admin/customers/a/b/tags", "/api/v1/admin/customers/c1/tags/other"])
    assert.ok(!isCustomerTagsPath(path), path)
})
