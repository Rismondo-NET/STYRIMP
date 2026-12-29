import fs from "node:fs"
import path from "node:path"
import { fileURLToPath } from "node:url"
import ts from "typescript"
import postcss from "postcss"

export const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..")
export function filesIn(directory, extensions) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
    const filename = path.join(directory, entry.name)
    return entry.isDirectory() ? filesIn(filename, extensions) : extensions.some(ext => filename.endsWith(ext)) ? [filename] : []
  })
}

export function collectClasses(projectRoot = root) {
  const root = projectRoot
  const sources = ["app", "components"].flatMap(dir => filesIn(path.join(root, dir), [".tsx", ".ts", ".jsx", ".js"]))
  const config = ts.readConfigFile(path.join(root, "tsconfig.json"), ts.sys.readFile)
  const options = ts.parseJsonConfigFileContent(config.config, ts.sys, root).options
  const program = ts.createProgram(sources, options)
  const checker = program.getTypeChecker()
  const used = new Map()
  const unresolved = new Set()

  function literalTypes(node) {
    const type = checker.getTypeAtLocation(node)
    const types = type.isUnion() ? type.types : [type]
    return types.every(t => t.isStringLiteral()) ? types.map(t => t.value) : []
  }
  function strings(node, seen = new Set()) {
    if (!node || seen.has(node)) return []
    seen = new Set(seen).add(node)
    if (ts.isStringLiteralLike(node)) return [node.text]
    if (ts.isJsxExpression(node)) return strings(node.expression, seen)
    if (ts.isParenthesizedExpression(node) || ts.isAsExpression(node) || ts.isNonNullExpression(node)) return strings(node.expression, seen)
    if (ts.isConditionalExpression(node)) return [...strings(node.whenTrue, seen), ...strings(node.whenFalse, seen)]
    if (ts.isBinaryExpression(node)) return node.operatorToken.kind === ts.SyntaxKind.PlusToken
      ? strings(node.left, seen).flatMap(a => strings(node.right, seen).map(b => a + b))
      : node.operatorToken.kind === ts.SyntaxKind.AmpersandAmpersandToken ? strings(node.right, seen)
      : node.operatorToken.kind === ts.SyntaxKind.BarBarToken || node.operatorToken.kind === ts.SyntaxKind.QuestionQuestionToken ? [...strings(node.left, seen), ...strings(node.right, seen)] : []
    if (ts.isTemplateExpression(node)) {
      let values = [node.head.text]
      for (const span of node.templateSpans) {
        const parts = strings(span.expression, seen)
        if (!parts.length && span.expression.getText() !== "className") unresolved.add(node.getText())
        values = values.flatMap(a => (parts.length ? parts : [""]).map(b => a + b + span.literal.text))
      }
      return values
    }
    if (ts.isObjectLiteralExpression(node)) return node.properties.flatMap(p => ts.isPropertyAssignment(p) ? strings(p.initializer, seen) : [])
    if (ts.isArrayLiteralExpression(node)) return node.elements.flatMap(e => strings(e, seen))
    if (ts.isElementAccessExpression(node)) return strings(node.expression, seen)
    if (ts.isCallExpression(node)) {
      if (node.expression.getText() === "cn") return node.arguments.flatMap(a => strings(a, seen))
      const symbol = checker.getSymbolAtLocation(node.expression)
      const values = (symbol?.declarations || []).flatMap(d => strings(d, seen))
      if (!values.length) unresolved.add(node.getText())
      return values
    }
    if (ts.isFunctionDeclaration(node) || ts.isArrowFunction(node) || ts.isFunctionExpression(node)) {
      if (node.body && !ts.isBlock(node.body)) return strings(node.body, seen)
      const values = []
      function returns(n) {
        if (ts.isReturnStatement(n)) values.push(...strings(n.expression, seen))
        else ts.forEachChild(n, returns)
      }
      if (node.body) returns(node.body)
      return values
    }
    if (ts.isVariableDeclaration(node)) return strings(node.initializer, seen)
    const typed = literalTypes(node)
    if (typed.length) return typed
    if (ts.isIdentifier(node)) {
      if (node.text === "className" || node.text === "undefined") return [] // Forwarded props are checked at their call sites.
      const symbol = checker.getSymbolAtLocation(node)
      const values = (symbol?.declarations || []).flatMap(d => strings(d, seen))
      if (!values.length) unresolved.add(node.getText())
      return values
    }
    if (ts.isPropertyAccessExpression(node)) {
      // CSS module selectors are local; only their global class neighbours belong in this check.
      if (ts.isIdentifier(node.expression)) {
        const declarations = checker.getSymbolAtLocation(node.expression)?.declarations || []
        const cssModule = declarations.some(d => ts.isImportClause(d) && ts.isImportDeclaration(d.parent)
          && ts.isStringLiteral(d.parent.moduleSpecifier) && d.parent.moduleSpecifier.text.endsWith(".module.css"))
        if (cssModule) return [""]
      }
      // next/font owns these generated classes; they are not authored CSS selectors.
      if (["variable", "className"].includes(node.name.text) && ts.isIdentifier(node.expression)) {
        const declarations = checker.getSymbolAtLocation(node.expression)?.declarations || []
        const generatedFont = declarations.some(d => {
          if (!ts.isVariableDeclaration(d) || !d.initializer || !ts.isCallExpression(d.initializer)) return false
          const imports = checker.getSymbolAtLocation(d.initializer.expression)?.declarations || []
          return imports.some(i => {
            // next/font/google has named exports, next/font/local a default one.
            const statement = ts.isImportSpecifier(i) ? i.parent.parent.parent : ts.isImportClause(i) ? i.parent : undefined
            return statement && ts.isImportDeclaration(statement) && ["next/font/google", "next/font/local"].includes(statement.moduleSpecifier.text)
          })
        })
        if (generatedFont) return [""]
      }
      const symbol = checker.getSymbolAtLocation(node)
      const values = (symbol?.declarations || []).flatMap(d => ts.isPropertyAssignment(d) ? strings(d.initializer, seen) : [])
      if (!values.length) unresolved.add(node.getText())
      return values
    }
    return []
  }
  for (const filename of sources) {
    const source = program.getSourceFile(filename)
    function visit(node) {
      if ((ts.isJsxAttribute(node) && node.name.getText() === "className") ||
          (ts.isPropertyAssignment(node) && node.name.getText() === "className")) {
        for (const value of strings(node.initializer)) {
          for (const name of value.trim().split(/\s+/).filter(Boolean)) {
            if (!/^[a-zA-Z_][\w-]*$/.test(name)) unresolved.add(value)
            else used.set(name, path.relative(root, filename))
          }
        }
      }
      ts.forEachChild(node, visit)
    }
    visit(source)
  }
  return { used, unresolved }
}

export function selectorClasses(selector) {
  return [...selector.matchAll(/\.([a-zA-Z_][\w-]*)/g)].map(match => match[1])
}

export function check(projectRoot = root) {
  const root = projectRoot
  const { used, unresolved } = collectClasses(root)
  const defined = new Map()
  const cssFiles = ["app", "components"].flatMap(dir => filesIn(path.join(root, dir), [".css"]))
    .filter(filename => !filename.endsWith(".module.css"))
  for (const filename of cssFiles) {
    postcss.parse(fs.readFileSync(filename, "utf8"), { from: filename }).walkRules(rule => {
      for (const name of selectorClasses(rule.selector)) defined.set(name, path.relative(root, filename))
    })
  }
  const missing = [...used.keys()].filter(name => !defined.has(name)).sort()
  const unused = [...defined.keys()].filter(name => !used.has(name)).sort()
  for (const name of missing) console.error(`Missing CSS: .${name} (${used.get(name)})`)
  for (const name of unused) console.error(`Unused CSS: .${name} (${defined.get(name)})`)
  for (const value of unresolved) console.error(`Unresolved class expression: ${value}`)
  console.log(`${used.size} used classes; ${defined.size} styled classes; ${missing.length} missing; ${unused.length} unused; ${unresolved.size} unresolved.`)
  return missing.length + unused.length + unresolved.size === 0
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  process.exitCode = check() ? 0 : 1
}
