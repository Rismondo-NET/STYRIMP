# Contributing to STYRIMP

Start with a small case that others can repeat. Name the STYRIMP version, the operating system, the role you used, what you expected and what you saw. Use invented names and data. Report security problems [privately](SECURITY.md).

## License of contributions

You keep your copyright and agree to license your contributions under [AGPL-3.0-only](LICENSE).
Sign off each commit with `git commit -s` to certify the [Developer Certificate of Origin 1.1](https://developercertificate.org/). Check that you have permission from your employer where needed.

For code or assets from elsewhere, including samples and generated code, describe the source and terms in your pull request. Keep the original notices and only include material you have the right to contribute under these terms.

## Set up

You need .NET SDK 10, Node 24, Python 3.11 or later and Docker. No Microsoft tenant is needed for the tests or the demo.

```bash
docker compose up -d                 # PostgreSQL for development, copy .env.example to .env first
dotnet build Platform.sln
(cd platform-frontend && npm ci && npm run demo)
```

The demo opens every page with fictional data at http://127.0.0.1:3000/preview/admin-overview.

## Check your change

```bash
# API. Database tests are skipped without a server where the user may create databases.
export STYRIMP_TEST_POSTGRES="Host=127.0.0.1;Port=5432;Username=...;Password=...;Database=postgres"
dotnet test --project tests/Platform.Tests/Platform.Tests.csproj

# Console
(cd platform-frontend && npm test && npm run check:css)
(cd platform-frontend && npm run build && npm run test:console)   # the build needs the three AZURE_AD_ values, any text works
python3 tools/ci.py frontend  # CI checks both against the reviewed limits. Remove fixed entries in tools/ci-baseline.json.

# Installer, updater and release
for test in deploy/tests/*_test.py; do python3 "$test"; done
python3 tools/release_check_test.py
python3 tools/release_check.py            # needs a Git checkout, reads the last commit
```

## Rules that protect customers

- Every customer route checks the signed-in user's customer. `RouteIsolationTests` fails if a route does not.
- Every change of state writes an audit event.
- Error messages say what happened and what to do next. Provider responses, tokens and stack traces never reach a user or a log.
- License and Azure orders at Microsoft are blocked in the adapter. Device changes are off until an installation turns them on. A pull request must not loosen either.
- v1 response shapes only grow. Describe a changed route in [docs/API.md](docs/API.md).
- Ask in an issue before you change the database, add a dependency or touch sign-in.
- After a dependency change run `python3 tools/licenses.py`. It collects the license texts that ship with STYRIMP.

## Pull requests

Keep one topic per pull request and add a test for new behaviour. Say what you checked and what you could not check. Screens need a picture in light and dark at 1440 and 690 pixels, taken from the demo.

Review new or changed images and fonts for private data, metadata and distribution rights before recording their paths and SHA-256 digests in `tools/reviewed-binaries.sha256`.

## Release recovery

If publication stops, rerun the failed job with the same tag and original workflow artifacts before they expire. Private releases verify both drafts and publish images before the stable release, while public releases publish only the source archive and checksum. If a tag, commit, file list or checksum differs, stop and investigate without moving the tag or replacing assets.
