#!/usr/bin/env python3
"""Offline first installation. Exercise the shipped entry points against disposable guest and Microsoft fakes."""
import signal
import time

from certificate_test import material
from installer_test import CLIENT, DEPLOY, GUIDED, Installer, PARTNER, SECRET, TENANT


def rehearse(name, interruption=None):
    guest = Installer()
    guest.setUp()
    try:
        # Even the certificate probe in status stays offline.
        guest.stub("openssl", '[[ $1 != s_client ]] && exec /usr/bin/openssl "$@"')
        (guest.source / "VERSION").write_text((DEPLOY.parent / "VERSION").read_text())
        chain = guest.base / "leaf.pem"
        chain.write_text(material(guest.base)["chain"])
        files = [str(chain), str(guest.base / "test.key")]
        sheet = guest.invoke(args=["--prepare"], lines=[GUIDED[0]])
        redirect = "https://" + GUIDED[0] + "/api/auth/callback/azure-ad"
        guest.assertIn(redirect, sheet)
        lines = ["", "pem", *files, TENANT, CLIENT, SECRET, PARTNER, SECRET]
        block = ""
        client = "20000000-0000-0000-0000-000000000002"
        entered = [GUIDED[0]]
        if name == "Wrong secret":
            block = "7000215"
            lines[7:7] = ["secret", "corrected_secret"]
        elif name == "Wrong client ID":
            block = "partner,700016"
            lines.append(client)
        elif name == "Consent delay":
            block = "partner,once,65001"
            lines.append("retry")
        elif interruption:
            entered.extend(lines[:-1])
            saved = guest.interrupt_questions(lines[:-1], "Partner Center secret (required): ", interruption)
            guest.assertEqual(saved["PARTNER_CENTER_CLIENT_ID"], PARTNER)
            # Accept the draft, name, certificate mode, paths and IDs. Supply both secrets again.
            lines = ["", SECRET, SECRET]

        lines.append("install")
        entered.extend(lines)
        output = guest.invoke(lines=lines, block=block)
        guest.assertIn("Review STYRIMP", output)
        guest.assertIn("MSP received a token", output)
        guest.assertIn("Partner Center received a token", output)
        if block:
            guest.assertIn({"7000215": "Invalid secret", "partner,700016": "Application not found",
                            "partner,once,65001": "Check admin consent"}[block], output)
            guest.assertEqual(guest.calls.read_text().count("token /"), 3)
        elif interruption:
            guest.assertIn("Found earlier answers", output)
        guest.assertIn("Machine installed", output)
        guest.assertIn("Waiting for first sign-in", output)
        guest.assertNotIn("Microsoft apps connected", output)
        if name == "First install":
            guest.assertIn("Waiting for a saved Partner Center result", guest.invoke("status", block="staff"))
            guest.assertIn("Microsoft apps connected", guest.invoke("status", block="connected"))
        prompts = guest.prompts.read_text().splitlines()
        guest.assertEqual(len(prompts), len(entered) + bool(interruption))
        copies = 1 + sum(value in (*files, TENANT, CLIENT, PARTNER, SECRET, "corrected_secret", client)
                         for value in entered)
        for value in (SECRET, "corrected_secret"):
            guest.assertNotIn(value, guest.calls.read_text() + guest.prompts.read_text())
        failures = int(bool(interruption or block))
        print(f"{name:20} {len(prompts):7} {len(entered):7} {copies:6} {failures:9} {failures:10}")
    finally:
        guest.doCleanups()


if __name__ == "__main__":
    start = time.monotonic()
    print("STYRIMP", (DEPLOY.parent / "VERSION").read_text().strip(), "offline rehearsal, synthetic results only")
    print("PEM, --prepare through approval. Actions count submitted answers, including Enter.")
    print("Copies count the Web address, certificate paths and app values, including corrections.")
    print("Case                 Prompts Actions Copies Dead ends Recoveries")
    for case in ("First install", "Wrong secret", "Wrong client ID", "Consent delay"):
        rehearse(case)
    rehearse("Ctrl+C", signal.SIGINT)
    rehearse("Lost SSH session", signal.SIGHUP)
    print("Baseline also exercised status with simulated sign-in and Partner Center evidence.")
    print(f"Finished in {time.monotonic() - start:.1f} seconds. No live services tested.")
