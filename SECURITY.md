# Reporting a security issue

Keep details of a vulnerability out of public issues and pull requests.

[Open a private report](https://github.com/Rismondo-NET/STYRIMP/security/advisories/new) on GitHub, or use **Security > Report a vulnerability** on the project page. If that is not available to you, open an issue that asks for a private contact and contains nothing else.

Describe in the report:

- the STYRIMP version and the guest operating system
- the role you were signed in with
- what you expected and what happened
- the shortest way to repeat it with invented data

Never attach client secrets, tokens, private keys, `styrimp.env`, backups, exported device files or real customer data. Remove host names, tenant IDs and mail addresses from logs and screenshots.

Fixes are made for the latest release. There is no guaranteed response time.

If your own installation is affected, replace the client secrets, check **Activity** for changes you did not make and keep a backup before you update. [Client secret replacement](docs/INSTALL.md#admin-client-secret-replacement) explains the steps.
