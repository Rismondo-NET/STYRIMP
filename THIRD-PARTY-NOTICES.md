# Third-party notices

STYRIMP uses the components below. Each keeps its own license. Exact versions are in `platform-frontend/package-lock.json` and the project files under `src/`. The table lists the libraries STYRIMP uses directly. [third-party-licenses.txt](platform-frontend/public/third-party-licenses.txt) has the license texts of these and of every library they bring along. Both images contain it, and a console serves it at `/third-party-licenses.txt`.

| Component | License |
| --- | --- |
| @tanstack/react-query | MIT |
| lucide-react | ISC and MIT (Feather icons) |
| next | MIT |
| next-auth | ISC |
| react | MIT |
| react-dom | MIT |
| CsvHelper | MS-PL OR Apache-2.0 |
| DotNetEnv | MIT |
| Hangfire.AspNetCore | LGPL-3.0-or-later |
| Hangfire.Core | LGPL-3.0-or-later |
| Hangfire.PostgreSql | LGPL-3.0 |
| Microsoft.Bcl.Cryptography | MIT |
| Microsoft.EntityFrameworkCore | MIT |
| Microsoft.EntityFrameworkCore.Design | MIT |
| Microsoft.EntityFrameworkCore.Relational | MIT |
| Microsoft.Extensions.Http | MIT |
| Microsoft.Graph | MIT |
| Microsoft.Identity.Web | MIT |
| Newtonsoft.Json | MIT |
| Npgsql.EntityFrameworkCore.PostgreSQL | PostgreSQL |
| System.Security.Cryptography.Pkcs | MIT |
| System.Security.Cryptography.Xml | MIT |

The container images also contain or use PostgreSQL (PostgreSQL License), Caddy (Apache-2.0), Node.js (MIT), .NET (MIT) and their Linux base images with their own notices.

[caniuse-lite](https://github.com/browserslist/caniuse-lite) by Ben Briggs, based on [Can I use](https://caniuse.com/) by Alexis Deveria and contributors, is included without local changes under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). The license text is in third-party-licenses.txt.

## Offline images

Ubuntu and Debian packages keep their copyright files under `/usr/share/doc` and shared texts under `/usr/share/common-licenses`. When offline images are distributed, the companion release includes `styrimp-sources-X.Y.Z-amd64.tar` with the matching OS sources, Alpine recipes and patches, Caddy and gosu sources, module notices, build instructions and image digests. Node.js source covers the bundled npm distribution. The .NET runtime retains its MIT license and third-party notices, which are copied into the archive.

The unmodified Hangfire DLLs can be replaced individually. Their sources are [Hangfire 1.8.25](https://github.com/HangfireIO/Hangfire/tree/1d4778c23410b365b5f9ce35458202efe0b0f3ea) and [Hangfire.PostgreSql 1.21.1](https://github.com/hangfire-postgres/Hangfire.PostgreSql/tree/e0a4001c6627695d61a0eea19d4403882e4cea34).

## Fonts

IBM Plex Mono, Copyright IBM Corp., SIL Open Font License 1.1. The text is in `platform-frontend/app/fonts/LICENSE.txt`.

## Microsoft trademarks

Microsoft, Microsoft 365, Azure, Entra, Autopilot, Windows, Teams and the other product names are trademarks of the Microsoft group of companies. STYRIMP is not made, sponsored or endorsed by Microsoft.

## Microsoft sign-in logo

The four-colour logo on “Sign in with Microsoft” identifies the sign-in provider. See [Microsoft’s sign-in guidance](https://learn.microsoft.com/en-us/entra/identity-platform/howto-add-branding-in-apps). This logo, including its appearance in sign-in screenshots, belongs to Microsoft.

## STYRIMP artwork

The STYRIMP name, logo, wordmark and sign-in illustration are excluded from the software license. No trademark or artwork license is granted here.
