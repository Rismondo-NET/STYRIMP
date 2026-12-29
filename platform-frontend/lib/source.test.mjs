import assert from "node:assert/strict"
import test from "node:test"
import { sourceLink } from "./source.ts"

test("only a public-facing HTTPS base can replace the upstream tag link", () => {
  for (const invalid of ["", "http://example.test/repo", "javascript:alert(1)", "https://", "https://user@example.test/repo",
    "https://example.test/repo?q=1", "https://example.test/repo#tag", "https://bad host/path"]) {
    assert.equal(sourceLink("1.2.3", invalid, ""), "https://github.com/Rismondo-NET/STYRIMP/tree/v1.2.3")
  }
  assert.equal(sourceLink("1.2.3", "https://example.test/my/fork/", ""), "https://example.test/my/fork/tree/v1.2.3")
})

test("a build without a release tag links to its exact commit", () => {
  const commit = "a".repeat(40)
  assert.equal(sourceLink("1.2.3", "", commit), "https://github.com/Rismondo-NET/STYRIMP/tree/" + commit)
  for (const other of ["", "main", "a".repeat(39), "../x"]) assert.match(sourceLink("1.2.3", "", other), /\/tree\/v1\.2\.3$/)
})
