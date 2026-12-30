import test from "node:test"
import assert from "node:assert/strict"
import { renderToStaticMarkup } from "react-dom/server"
import { releaseNotes } from "./release-notes.ts"

const render = source => renderToStaticMarkup(releaseNotes(source))

test("notes continue the page headings and format lists, emphasis and code", () => {
  const html = render("## Release\n###### Fixes\n- **Fast** *search*\n- `Tag`\n1. Read\n~~~\n<a>\n~~~")
  assert.equal(html, "<h3>Release</h3><h4>Fixes</h4><ul><li><strong>Fast</strong> <em>search</em></li><li><code>Tag</code></li></ul><ol start=\"1\"><li>Read</li></ol><pre><code>&lt;a&gt;</code></pre>")
})

test("only honest HTTPS links with an isolated, visible destination are active", () => {
  const html = render("[Guide](https://docs.example.org:8443/path)")
  assert.match(html, /href="https:\/\/docs.example.org:8443\/path"/)
  assert.match(html, /rel="noopener noreferrer"/)
  assert.match(html, /<bdi dir="ltr">docs.example.org:8443<\/bdi>/)
  for (const url of ["https://user@docs.test", "https://docs.test\\x", "//docs.test", "http://docs.test", "javascript:x", "https://docs.test/\u202e"])
    assert.doesNotMatch(render(`[Guide](${url})`), /<a /)
  for (const label of ["other.test", "other。test", "other．test", "other.**test**", "other\u200b.test", " ", "192.0.2.1", "https://docs.test/else"])
    assert.doesNotMatch(render(`[${label}](https://docs.test)`), /<a /)
  const hostile = render("<script>x</script> ![Alt](https://images.test)\n\u202e[Guide](https://docs.test)\u0000")
  assert.match(hostile, /&lt;script&gt;x&lt;\/script&gt; Alt/)
  assert.doesNotMatch(hostile, /<script|<img|<a |\u202e|\u0000/)
})

test("16 KiB of unmatched delimiters remain bounded", { timeout: 3000 }, () => {
  for (const token of ["[", "[](", "*_[", " ", "`", "![a](", "~"]) {
    const source = token.repeat(Math.ceil(16384 / token.length)).slice(0, 16384)
    assert.doesNotThrow(() => render(source))
  }
})

test("tabs stay in fenced code and become spaces elsewhere", () => {
  assert.equal(render("one\ttwo\n~~~\n\tindented\n~~~"), "<p>one two</p><pre><code>\tindented</code></pre>")
})

test("thematic breaks and dates stay out of lists", () => {
  assert.equal(render("* * *\n2026. Released"), "<hr/><p>2026. Released</p>")
})

test("an address or host label already names the destination", () => {
  for (const label of ["docs.example", "https://docs.example", "https://docs.example/"]) {
    const html = render(`[${label}](https://docs.example)`)
    assert.equal(html.replace(/<[^>]*>/g, ""), label)
    assert.match(html, /<a href=/)
  }
})
