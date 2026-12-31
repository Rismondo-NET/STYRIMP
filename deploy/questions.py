"""Guided setup. Secrets and certificate material stay in memory until consent."""
import base64
from datetime import datetime
import getpass
from http.client import HTTPSConnection, HTTPException
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import textwrap
import uuid
import warnings
from urllib.parse import urlencode

import guest
from certificate import missing_name, openssl, resolves
from updater import REPOSITORY, TOKEN, canonical

# Shared with the console, so both offer the same manifest.
TEMPLATE = Path(__file__).resolve().parent.parent / "platform-frontend/lib/client-secrets/manifest-template.json"
HOST = "STYRIMP_HOSTNAME"
HTTPS = "STYRIMP_HTTPS_PORT"
HTTP = "STYRIMP_HTTP_PORT"
CUSTOMER = "STYRIMP_CUSTOMER_HOSTNAME"
EXTERNAL = "STYRIMP_EXTERNAL_HOSTNAME"
MODE = "STYRIMP_TLS_MODE"
KEY = "CLIENT_SECRETS_ENCRYPTION_KEY"
TENANT = "AZURE_AD_TENANT_ID"
CLIENT = "AZURE_AD_CLIENT_ID"
PARTNER = "PARTNER_CENTER_CLIENT_ID"
PARTNER_TENANT = "PARTNER_CENTER_TENANT_ID"
CERT = "STYRIMP_TLS_CERT_FILE"
PRIVATE = "STYRIMP_TLS_KEY_FILE"
PFX = "STYRIMP_TLS_PFX_FILE"
PASS = "STYRIMP_TLS_PFX_PASSWORD"
PORTAL = "CUSTOMER_PORTAL_CLIENT_ID"
PORTAL_SECRET = "CUSTOMER_PORTAL_CLIENT_SECRET"
EXPIRY_HELP = "Enter the expiry date from Entra (DD.MM.YYYY). Skip to record it later in Settings > App registrations. No reminders until then."
FIELDS = {
    HOST: ("Console DNS name", "Ask your DNS administrator for the guest name, e.g. portal.example.org."),
    HTTPS: ("HTTPS port", "The browser connects here. Use 443 unless already taken.", "443"),
    HTTP: ("HTTP port", "Caddy redirects this port to HTTPS. Usually 80.", "80"),
    EXTERNAL: ("External DNS name", "Only for a different Entra application proxy URL, e.g. app.example.org.", ""),
    CUSTOMER: ("Customer DNS name", "Optional customer-only portal address.", ""),
    MODE: ("Certificate mode", "Use pem or pfx from your CA. Choose internal only for labs. Browsers will warn."),
    CERT: ("PEM chain", "Full chain from your CA, leaf first, e.g. /root/fullchain.pem."),
    PRIVATE: ("PEM key", "Matching unencrypted key from your CA export, e.g. /root/tls.key."),
    PFX: ("PFX file", "Certificate and key from your CA, e.g. /root/portal.pfx."),
    PASS: ("PFX password", "Use the password set when exporting the PFX."),
    TENANT: ("STYRIMP - MSP tenant ID", "Overview > Directory (tenant) ID identifies the sign-in directory."),
    CLIENT: ("STYRIMP - MSP client ID", "Overview > Application (client) ID identifies the web app."),
    "AZURE_AD_CLIENT_SECRET": ("STYRIMP - MSP secret", "Certificates & secrets > Client secrets. Copy Value, never Secret ID."),
    "AZURE_AD_CLIENT_SECRET_EXPIRY": ("STYRIMP - MSP expiry", EXPIRY_HELP, ""),
    "PARTNER_CENTER_TENANT_ID": ("STYRIMP - Partner Center tenant ID", "Your partner directory, the same as the sign-in tenant. Keep the default.", None),
    PARTNER: ("STYRIMP - Partner Center client ID", "The App ID shown in App management."),
    "PARTNER_CENTER_CLIENT_SECRET": ("STYRIMP - Partner Center secret", "The Key from App management. Partner Center shows it once."),
    "PARTNER_CENTER_CLIENT_SECRET_EXPIRY": ("STYRIMP - Partner Center expiry", EXPIRY_HELP, ""),
    "DEVICES_PROVIDER_WRITES_ENABLED": ("Device changes", "true permits real registrations, removals and moves. Leave false.", "false"),
    "BACKGROUND_JOBS_ENABLED": ("Background jobs", "true runs sync, file validation and mail delivery. false pauses them.", "true"),
    "UPDATE_REPOSITORY": ("Release repository", "GitHub owner/name for releases. Change only for a trusted fork.", "Rismondo-NET/STYRIMP"),
    "UPDATE_GITHUB_TOKEN": ("GitHub token", "Leave blank for public releases. For a private fork, use a fine-grained token with Contents read only.", ""),
    KEY: ("Encryption key", "Enter generates a key for stored credentials. Or supply 32 bytes in base64.", ""),
    PORTAL: ("STYRIMP - Customer Portal client ID", "Required for customer sign-in. Leave both fields blank for staff only.", ""),
    PORTAL_SECRET: ("STYRIMP - Customer Portal secret", "Enter the STYRIMP - Customer Portal secret value only if using organisation sign-in.", ""),
    "CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY": ("STYRIMP - Customer Portal expiry", EXPIRY_HELP, ""),
}
SECTIONS = {HOST: "Console and network",
            TENANT: "1. STYRIMP - MSP | Entra admin center > App registrations > web app\nExample ID format  11111111-1111-1111-1111-111111111111",
            "PARTNER_CENTER_TENANT_ID": "2. STYRIMP - Partner Center | Partner Center > Settings > Account settings > App management\nA separate app, not STYRIMP - MSP. Example client ID format\n22222222-2222-2222-2222-222222222222"}
SECRET = {KEY, PASS, PORTAL_SECRET, "AZURE_AD_CLIENT_SECRET", "PARTNER_CENTER_CLIENT_SECRET", "UPDATE_GITHUB_TOKEN"}
# Only ask about a port when it cannot be used. Both apps share the MSP directory.
AUTOMATIC = {HTTPS, HTTP, PARTNER_TENANT}
ADVANCED = {EXTERNAL, CUSTOMER, "DEVICES_PROVIDER_WRITES_ENABLED", "BACKGROUND_JOBS_ENABLED",
            "UPDATE_REPOSITORY", "UPDATE_GITHUB_TOKEN", KEY, PORTAL, PORTAL_SECRET,
            "AZURE_AD_CLIENT_SECRET_EXPIRY", "PARTNER_CENTER_CLIENT_SECRET_EXPIRY", PORTAL_SECRET + "_EXPIRY"}


class Problem(Exception):
    pass


class ResumeCorrection(Problem):
    """Saved credentials need interactive correction."""


class ContinueLater(Exception):
    """Stop before installation, retaining any saved answers."""


def read_answers(path):
    answers = {}
    for number, line in enumerate(path.read_text().splitlines(), 1):
        if not line or line.startswith("#"):
            continue
        key, sep, value = line.partition("=")
        key = canonical(key)
        if not sep or key not in FIELDS:
            name = key if sep and re.fullmatch("[A-Za-z_][A-Za-z_0-9]*", key) else "invalid key"
            raise Problem(f"Unknown setting {name} in {path.resolve()} line {number}. Check answers.env.example.")
        if len(value) >= 2 and value[0] == value[-1] and value[0] in "'\"":
            value = value[1:-1]
        if key in answers and answers[key] != value:
            raise Problem(f"Conflicting values for {key} in {path.resolve()}. Supply one value.")
        answers[key] = value
    return answers


def address(a):
    return "https://" + a[HOST].lower() + ("" if a[HTTPS] == "443" else ":" + a[HTTPS])


CUSTOMER_CALLBACK = "/api/customer-auth/callback/customer"


def callbacks(a, customer):
    hosts = [a[HOST].lower()] + [a[k].lower() for k in (EXTERNAL, CUSTOMER) if a.get(k) and (customer or k != CUSTOMER)]
    if (any(not valid_dns(host) for host in hosts) or len(set(hosts)) != len(hosts)
            or not re.fullmatch("[1-9][0-9]{0,4}", a[HTTPS]) or int(a[HTTPS]) > 65535):
        raise Problem("Check the DNS names and HTTPS port. Use a different full name for each host.")
    origins = [address(a)] + ["https://" + host for host in hosts[1:]]
    path = CUSTOMER_CALLBACK if customer else "/api/auth/callback/azure-ad"
    uris = [origin + path for origin in origins]
    if any(len(uri) > 256 for uri in uris):
        raise Problem("Microsoft limits a redirect address to 256 characters. Use a shorter DNS name.")
    return uris


def build_manifest(key, client_id, a):
    app_id = client_id.strip().lower()
    if not app_id or validate(key, app_id, {}) or app_id == str(uuid.UUID(int=0)):
        raise Problem("Copy the Application (client) ID from Overview as a complete GUID with hyphens.")
    template = json.loads(TEMPLATE.read_text())
    manifest = {"appId": app_id}

    def definition_id(value):
        return str(uuid.uuid5(uuid.UUID(app_id), value))

    customer = key == PORTAL
    app = template["customer" if customer else "staff"]
    scope = template["scope"]
    scope_id = definition_id(scope["value"])
    manifest["signInAudience"] = app["signInAudience"]
    manifest["identifierUris"] = ["api://" + app_id]
    api = manifest["api"] = {}
    if customer:
        api["requestedAccessTokenVersion"] = app["requestedAccessTokenVersion"]
    api["oauth2PermissionScopes"] = [{"id": scope_id, **scope, **app["scope"]}]
    manifest["optionalClaims"] = app["optionalClaims"]
    if not customer:
        manifest["appRoles"] = [{"id": definition_id(role["value"]), **role} for role in app["appRoles"]]
    manifest["web"] = {"redirectUris": callbacks(a, customer)}
    first = json.dumps(manifest, indent=2)
    manifest["requiredResourceAccess"] = [
        {"resourceAppId": template["graph"],
         "resourceAccess": [{"id": item["id"], "type": item["type"]} for item in template["graphScopes"]]},
        {"resourceAppId": app_id, "resourceAccess": [{"id": scope_id, "type": "Scope"}]},
    ]
    return [first, json.dumps(manifest, indent=2)]


def print_manifests(a):
    print("\nNew apps only: just registered, without a secret, consent or other settings.")
    print("Pasting over an existing or shared app would drop its other settings.")
    print("If an address changes later, edit it under Authentication > Web. Do not paste a manifest again.")
    print("Follow the manual steps in docs/APP-REGISTRATION.md for those apps. After setup, Check manifest helps in the console.")
    print("Register MSP as single tenant or Customer Portal as multitenant (work or school only).")
    print("Leave Redirect URI empty. Create the Partner Center app in Partner Center, without a manifest.")
    choices = {"1": CLIENT, "2": PORTAL}
    saved = {key: a.get(key, "").strip().lower() for key in (CLIENT, PARTNER, PORTAL)}
    # Every ID of this run stays reserved for its app, also after another one is entered.
    used = {key: {value} - {""} for key, value in saved.items()}
    while True:
        try:
            choice = input("Manifest: 1 MSP, 2 Customer Portal, Enter to finish: ").strip()
            if not choice:
                return
            if choice not in choices:
                print("Type 1 for MSP, 2 for Customer Portal or press Enter to finish.")
                continue
            key = choices[choice]
            while True:
                client = input(FIELDS[key][0] + " from Overview (never a secret, Enter to skip): ").strip()
                if not client:
                    break
                try:
                    blocks = build_manifest(key, client, a)
                    client = client.lower()
                    if any(client in ids for other, ids in used.items() if other != key):
                        raise Problem("This client ID belongs to another STYRIMP app. Each app needs its own registration.")
                    if client == saved[key]:
                        raise Problem("Setup already saved this app. Keep its manifest and follow the manual steps in the guide.")
                    used[key].add(client)
                    break
                except Problem as error:
                    print(error)
            if not client:
                continue
            print("\nIn Entra > Manifest, check that appId matches. Replace all of the text with manifest 1 and save.")
            print("Then do the same with manifest 2. If Entra refuses a save, reload and use the manual steps in the guide.")
            print("\nManifest 1: sign-in, addresses and the scope")
            print(blocks[0])
            print("\nManifest 2: the same settings with the five delegated permissions")
            print(blocks[1])
            print("Review the five permissions before consent. Create the secret separately.")
            if key == CLIENT:
                print("Verify partner consent. Assign Partner.Admin to two directory members in Enterprise apps.")
            else:
                print("Each customer administrator reviews consent. Approve access and assign roles in STYRIMP.")
        except EOFError:
            return


def redirects(a, prepare=False):
    if prepare:
        print("\nSTYRIMP - MSP  |  docs/APP-MSP.md")
        print("Staff must be partner directory members. Add acct to access tokens.")
    else:
        print("Web redirect URI for STYRIMP - MSP")
    # Staff never sign in on the customer host, so its address belongs only to the customer app.
    for uri in callbacks(a, False):
        print(uri)
    if prepare:
        print("\nSTYRIMP - Partner Center  |  docs/APP-PARTNER-CENTER.md")
        print("Use App management in Partner Center. No redirect URI or delegated permission needed.")
        print("\nSTYRIMP - Customer Portal (required for customer sign-in)  |  docs/APP-CUSTOMER-PORTAL.md")
        print("Request v2 access tokens with acct and amr. Members need MFA. Guests cannot sign in.")
    if prepare or (a.get(PORTAL) and a.get(PORTAL_SECRET)):
        if not prepare:
            print("STYRIMP - Customer Portal redirect URI", end=" ")
        for uri in callbacks(a, True):
            print(uri)


def prepare(a, draft, advanced=False):
    keys = (HOST, HTTPS, HTTP, EXTERNAL, CUSTOMER)
    for key in keys:
        if not use_default(key, a, draft, advanced):
            ask(key, a, False, draft=draft)
    if advanced:
        while True:
            for i, key in enumerate(keys, 1):
                print(f"{i}. {FIELDS[key][0]}  {a[key] or 'none'}")
            choice = input("Press Enter to print the addresses or type an item number to edit: ").strip()
            if not choice:
                break
            if choice.isdecimal() and len(choice) == 1 and 1 <= int(choice) <= len(keys):
                ask(keys[int(choice) - 1], a, False, edit=True, draft=draft)
    guest.check_dns(a[HOST])
    print("\nApp registrations — each HTTPS redirect URI goes under Web. New apps can use the manifests below.")
    redirects(a, prepare=True)
    # Only the addresses are in the answers here. The saved client IDs keep one app from getting another app's manifest.
    print_manifests({**(draft.answers if draft else {}), **a})
    print("\nBring back the partner tenant ID and each app's client ID,")
    print("secret Value (Key in Partner Center) and expiry date (DD.MM.YYYY).")
    print("Keep the Value private. The Secret ID will not work.")


def relevant(key, a):
    if key == PORTAL_SECRET + "_EXPIRY":
        return bool(a.get(PORTAL_SECRET) or a.get(key))
    if key in (CERT, PRIVATE):
        return a[MODE] == "pem"
    if key in (PFX, PASS):
        return a[MODE] == "pfx"
    return True


def certificate(a):
    if a[MODE] == "internal":
        return {}
    if a[MODE] == "pem":
        chain, private = Path(a[CERT]).read_bytes(), Path(a[PRIVATE]).read_bytes()
    else:
        for option in ([], ["-legacy"]):
            try:
                data = openssl("pkcs12", *option, "-nodes", "-in", a[PFX], "-passin", "stdin",
                               data=(a[PASS] + "\n").encode())
                break
            except subprocess.CalledProcessError:
                if option:
                    raise
        chain = b"".join(re.findall(rb"-----BEGIN CERTIFICATE-----.*?-----END CERTIFICATE-----\n", data, re.S))
        private = openssl("pkey", "-passin", "pass:", data=data)
    if openssl("pkey", "-pubout", "-passin", "pass:", data=private) != openssl("x509", "-noout", "-pubkey", data=chain):
        raise Problem("The key does not match the certificate. Check the CA export.")
    check_names(chain, a)
    return {"tls.crt": chain, "tls.key": private}


def check_names(chain, a):
    openssl("x509", "-noout", "-checkend", "0", data=chain)
    if a.get(CUSTOMER):
        missing = missing_name(chain, [a[k] for k in (HOST, EXTERNAL, CUSTOMER) if a.get(k)])
        if missing:
            raise Problem(f"Certificate does not cover {missing}. Edit the DNS name or certificate.")
        return
    for name in (a[HOST], a.get(EXTERNAL)):
        if name:
            check = subprocess.run(["openssl", "x509", "-noout", "-checkhost", name],
                                   input=chain, capture_output=True, timeout=5)
            if b" does match " not in check.stdout:
                raise Problem(f"Certificate does not cover {name}. Edit the DNS name or certificate.")


def valid_dns(value):
    return len(value) <= 253 and "." in value and not value.rpartition(".")[2].isdecimal() and all(
        re.fullmatch("[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", label) for label in value.split("."))


def validate(key, value, a):
    if "'" in value or not value.isprintable():
        return "Remove single quotes and control characters."
    if key.endswith("_SECRET_EXPIRY"):
        try:
            if re.fullmatch(r"[0-9]{2}\.[0-9]{2}\.[0-9]{4}", value) and datetime.strptime(value, "%d.%m.%Y").year > 1:
                return
        except ValueError:
            pass
        return "Enter a valid expiry date as DD.MM.YYYY or leave it blank."
    if key == PORTAL_SECRET and value and not value.strip():
        return "Enter the STYRIMP - Customer Portal secret or leave it empty."
    if key in (HOST, EXTERNAL, CUSTOMER):
        if value.lower() in [a.get(k, "").lower() for k in (HOST, EXTERNAL, CUSTOMER) if k != key]:
            return "Use different names for the console, external address and customer portal."
        if not valid_dns(value):
            return "Enter a full DNS name without protocol, path or port."
        if len("https://" + value + ":65535" + CUSTOMER_CALLBACK) > 256:
            return "This name is too long for a Microsoft sign-in address. Use a shorter DNS name."
        if key == CUSTOMER and not resolves(value):
            return "The customer name does not resolve. Check DNS and try again."
    elif key in (HTTPS, HTTP):
        if not re.fullmatch("[1-9][0-9]{0,4}", value) or int(value) > 65535:
            return "Choose a port from 1 to 65535."
        if value == a.get(HTTPS if key == HTTP else HTTP):
            return "Use different HTTP and HTTPS ports."
        if not guest.free(int(value)):
            return f"Port {value} is unavailable.{guest.listener(value)} Choose another or type check again."
    elif key == MODE and value not in ("pem", "pfx", "internal"):
        return "Choose pem, pfx or internal."
    elif key in (CERT, PRIVATE, PFX):
        if not Path(value).is_file() or not os.access(value, os.R_OK):
            return "Supply a readable file."
        if key == CERT:
            check_names(Path(value).read_bytes(), a)
    elif key.endswith("_ID"):
        if not re.fullmatch("[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", value):
            return "Copy the complete GUID including hyphens from Overview."
        if key == "PARTNER_CENTER_TENANT_ID" and value.lower() != a[TENANT].lower():
            return "Use the same partner directory for STYRIMP - MSP and STYRIMP - Partner Center."
        if key == PORTAL and value.lower() in (a.get(CLIENT, "").lower(), a.get(PARTNER, "").lower(), "00000000-0000-0000-0000-000000000000"):
            return "Use a separate STYRIMP - Customer Portal client ID."
        if key in (CLIENT, PARTNER) and value.lower() == a.get(PARTNER if key == CLIENT else CLIENT, "").lower():
            return "Use separate client IDs for the two apps."
    elif key.endswith("_ENABLED") and value not in ("true", "false"):
        return "Enter true or false."
    elif key == "UPDATE_REPOSITORY" and not re.fullmatch(REPOSITORY, value):
        return "Enter owner/name."
    elif key == "UPDATE_GITHUB_TOKEN" and not re.fullmatch(TOKEN, value):
        return "Check the GitHub token format."
    elif key == KEY and (not re.fullmatch("[A-Za-z0-9+/]{43}=", value) or len(base64.b64decode(value)) != 32):
        return "Use a base64-encoded 32-byte key."


def use_default(key, a, draft, advanced=False):
    """Take the default or the earlier answer without a question. A value that does not fit is asked for."""
    if key not in AUTOMATIC and (advanced or key not in ADVANCED):
        return False
    if key in a or (key == PORTAL_SECRET and a[PORTAL]):
        return False
    value = FIELDS[key][2] or (a[TENANT] if key == "PARTNER_CENTER_TENANT_ID" else "")
    if draft and key not in SECRET:
        value = draft.answers.get(key, value)
    if value and validate(key, value, a):
        return False
    a[key] = value
    if draft and key in (HTTPS, HTTP) and key not in draft.answers:
        draft.remember(key, value)
    return True


def hidden(prompt):
    if not sys.stdin.isatty():
        return input(prompt)
    with warnings.catch_warnings():
        warnings.simplefilter("error", getpass.GetPassWarning)
        try:
            return getpass.getpass(prompt)
        except getpass.GetPassWarning:
            raise Problem("Cannot hide the secret. Use a private terminal or answers file.")


def ask(key, a, unattended, edit=False, correcting=False, draft=None, ask_expiry=True, typed=None):
    label, reason, *defaults = FIELDS[key]
    default = (defaults[0] if defaults else "") or (a[TENANT] if key == "PARTNER_CENTER_TENANT_ID" else "")
    if key == HOST and not unattended:
        default = guest.output("hostname", "-f") or ""
        if validate(HOST, default, a):
            default = ""
    if draft and key not in SECRET:
        default = draft.answers.get(key, default)
    if edit:
        default = a.get(key, default)
    value = typed if edit else a.get(key)
    previous = None
    if value is None and default and not edit and not unattended and key in (HTTPS, HTTP):
        busy = validate(key, default, a)
        if busy:
            print(busy)
            previous, default, defaults = default, "", []
    while True:
        if value is None and not unattended:
            print(reason)
            clearable = key.endswith("_SECRET_EXPIRY") or key in (PORTAL, PORTAL_SECRET, EXTERNAL, CUSTOMER, "UPDATE_GITHUB_TOKEN", KEY)
            if correcting:
                prompt = label + " (enter a replacement or type cancel): "
            elif edit and clearable:
                prompt = label + " (Enter keeps it, none clears it): "
            elif edit and key in SECRET:
                prompt = label + " (Enter keeps the current value): "
            elif default and clearable and draft:
                prompt = label + f" (Enter for {default}, none clears it): "
            elif default:
                prompt = label + f" (Enter for {default}): "
            else:
                prompt = label + (" (optional): " if defaults else " (required): ")
            value = (hidden if key in SECRET else input)(prompt)
            if correcting and value.lower() == "cancel":
                return False
            if correcting and not value:
                value = None
                continue
            if clearable and (edit or (draft and default)) and value.lower() == "none":
                a[key] = ""
                if key == PORTAL_SECRET:
                    a[key + "_EXPIRY"] = ""
                if draft:
                    draft.remember(key + "_EXPIRY" if key == PORTAL_SECRET else key, "")
                return
            if key in (CERT, PRIVATE, PASS, PFX) and value == "review":
                a.setdefault(key, "")
                return
            if previous and key in (HTTPS, HTTP) and value.lower() == "check again":
                value = previous
        value = value or default
        error = None
        try:
            if value:
                error = validate(key, value, a)
                if not unattended and key in (CLIENT, PARTNER) and value.lower() == a.get(PORTAL, "").lower():
                    error = "Use a separate STYRIMP - Customer Portal client ID."
                if unattended and error == "Use separate client IDs for the two apps.":
                    if key == PARTNER:
                        print("attention  Both apps use the same client ID. Verify the app registrations.")
                    error = None
            elif not defaults:
                error = "A value is required."
            if key == PASS and not unattended and value.lower() == "change file":
                ask(PFX, a, False, True, draft=draft)
                value = None
                continue
            if not error and key in (PRIVATE, PASS):
                certificate({**a, key: value})
        except (OSError, ValueError, subprocess.SubprocessError, Problem) as exc:
            error = str(exc) if isinstance(exc, Problem) else "Check certificate format, expiry, key and password."
        if not error:
            changed = edit and key.endswith("_CLIENT_SECRET") and value != a.get(key)
            if key == TENANT and edit and PARTNER_TENANT in a and a[TENANT] != value:
                a[PARTNER_TENANT] = value
                print("STYRIMP - Partner Center now uses the same tenant ID.")
            a[key] = value
            if draft and draft.answers.get(key) != value:
                draft.remember(key, value)
            if changed:
                date = key + "_EXPIRY"
                supplied = a.pop(date, None)
                if value and (ask_expiry or supplied):
                    ask(date, a, False, draft=draft)
                elif supplied is not None:
                    a[date] = ""
            return True
        if unattended:
            raise Problem(f"{key} — {error}")
        print(label + " —", error)
        if key in (CERT, PRIVATE, PASS, PFX):
            print("Type review to correct another item or change certificate mode.")
        # Enter alone keeps the last typed value, so check again still knows it.
        previous, value = value or previous, None


REFUSALS = {
    90002: ("TENANT_ID", "Tenant not found. Copy the Directory (tenant) ID from Overview."),
    900023: ("TENANT_ID", "Invalid tenant. Copy the Directory (tenant) ID from Overview."),
    700016: ("CLIENT_ID", "Application not found. Check the Application (client) ID and Directory (tenant) ID."),
    7000112: ("CLIENT_ID", "Application disabled. Ask an administrator to enable it or correct the client ID."),
    7000215: ("CLIENT_SECRET", "Invalid secret. The client ID may belong to another app."),
    7000222: ("CLIENT_SECRET", "This client secret has expired in Entra. Create a new secret and paste its Value."),
}


APPS = {
    "AZURE_AD_": ("STYRIMP - MSP", "https://graph.microsoft.com/.default"),
    "PARTNER_CENTER_": ("STYRIMP - Partner Center", "https://api.partnercenter.microsoft.com/.default"),
}
SECRET_REFUSALS = [refusal for refusal in REFUSALS.values() if refusal[0] == "CLIENT_SECRET"]
CONSENT = "consent"
RESOURCE = "resource"


def token_check(a, prefix, scope):
    # Never follow redirects or pass credentials to another process.
    tenant = a[prefix + "TENANT_ID"]
    body = urlencode(dict(grant_type="client_credentials", scope=scope,
                          client_id=a[prefix + "CLIENT_ID"], client_secret=a[prefix + "CLIENT_SECRET"]))
    conn = None
    try:
        conn = HTTPSConnection("login.microsoftonline.com", timeout=8)
        conn.request("POST", f"/{tenant}/oauth2/v2.0/token", body,
                     {"Content-Type": "application/x-www-form-urlencoded"})
        response = conn.getresponse()
        data = json.loads(response.read(65536))
        if isinstance(data, dict):
            token = data.get("access_token")
            if response.status == 200 and isinstance(token, str) and token.strip():
                return True
            codes = data.get("error_codes")
            if response.status in (400, 401, 403):
                code = codes[0] if isinstance(codes, list) and codes and type(codes[0]) is int else None
                if code == 500011:
                    return RESOURCE
                if data.get("error") == "consent_required" or code in (65001, 90094, 900941):
                    return CONSENT
                return REFUSALS.get(code)
    except (OSError, HTTPException, ValueError, RecursionError):
        pass
    finally:
        if conn is not None:
            conn.close()


def correction_field(a, prefix, result, draft, ask_expiry=True):
    can_swap = result == REFUSALS[7000215] and all(a.get(k) and not validate(k, a[k], a) for k in (CLIENT, PARTNER))
    # People paste the new secret as soon as Microsoft rejects the old one. Keep that answer off the screen.
    read = hidden if result == REFUSALS[7000215] else input
    if result in (CONSENT, RESOURCE):
        prompt = "Press Enter to retry, type later to pause or back to correct a value: "
    elif result == REFUSALS[7000215]:
        if can_swap:
            print("If the two client IDs are reversed, type swap to switch them.")
        print("To correct another value, type client or tenant. Type retry to check again or later to pause.")
        name = "Key" if prefix == "PARTNER_CENTER_" else "secret Value"
        prompt = f"Paste the new {name} or type one of these words (input stays hidden): "
    else:
        print("If you just registered the app, Microsoft may need time to recognise it.")
        print("Press Enter to retry, type later to pause, or back to correct a field.")
        prompt = FIELDS[prefix + "CLIENT_ID"][0] + " (paste a replacement or type tenant to change the directory): "
    while True:
        value = read(prompt).strip()
        choice = value.lower()
        if choice in ("", "retry"):
            return None
        if choice in ("later", "cancel"):
            raise ContinueLater
        if choice == "back" and read is not hidden:
            choice = input("Which value should change? Type tenant, client or secret: ").strip().lower()
            if choice not in ("tenant", "client", "secret"):
                continue
        if can_swap and choice == "swap":
            return "swap"
        if choice == "client":
            return prefix + "CLIENT_ID"
        if choice == "tenant":
            return TENANT
        if choice == "secret":
            return prefix + "CLIENT_SECRET"
        if read is hidden and choice not in ("back", "swap"):
            print("Checking the entered value as the new secret.")
            if ask(prefix + "CLIENT_SECRET", a, False, edit=True, correcting=True, draft=draft,
                   ask_expiry=ask_expiry, typed=value) is False:
                raise ContinueLater
            return None
        if result == REFUSALS[700016]:
            # A pasted ID goes through the same validation and draft handling as the original.
            key = prefix + "CLIENT_ID"
            a[key] = value
            ask(key, a, False, draft=draft)
            return None


def check_credentials(a, unattended, *, resume=False, retained_refusals=None, draft=None, apps=APPS, ask_expiry=True,
                      checked=None):
    # Only track apps that have reached their secret question. A config file may
    # already contain other fields which have not yet been validated.
    if checked is None:
        checked = {}
    pending = list(apps)
    while pending:
        prefix = pending.pop(0)
        app, scope = APPS[prefix]
        if prefix == "AZURE_AD_":
            print("STYRIMP - MSP needs acct in access tokens. Without it every administrator is refused.")
            print("An app token cannot verify acct, staff roles, admin consent or Partner Center access.")
        while True:
            if prefix == "PARTNER_CENTER_" and a[PARTNER_TENANT].lower() != a[TENANT].lower():
                message = "Use the same partner directory for STYRIMP - MSP and STYRIMP - Partner Center."
                if unattended:
                    raise ResumeCorrection(message)
                print(message)
                if not ask(PARTNER_TENANT, a, False, edit=True, correcting=True, draft=draft):
                    return False
            ids = [a[prefix + "TENANT_ID"].lower(), a[prefix + "CLIENT_ID"].lower()]
            if retained_refusals and prefix in retained_refusals and retained_refusals[prefix][1:] != ids:
                del retained_refusals[prefix]  # Microsoft refused another registration, not this one.
            result = token_check(a, prefix, scope)
            checked[prefix] = result is True
            # Only an answer that proves the registration exists settles an earlier refusal.
            # Without an answer, or with an unclear one, the refusal stands.
            if retained_refusals is not None and (result is True or result == CONSENT or result in SECRET_REFUSALS):
                retained_refusals.pop(prefix, None)
            if result is True:
                print(f"passed     {app} received a token.")
                break
            if not result:
                print(f"attention  {app} credentials were not checked.")
                if guest.proxy_configured():
                    print("A configured proxy is not used for this check.")
                break
            if result in (CONSENT, RESOURCE):
                if prefix == "PARTNER_CENTER_":
                    print(f"attention  {app} could not get a token. Check the tenant ID and web app in Partner Center App management.")
                elif result == RESOURCE:
                    print(f"attention  {app} could not find the requested service. Check the tenant ID and admin consent.")
                else:
                    print(f"attention  {app} needs consent or a recent change is still taking effect. Check admin consent.")
                if unattended or resume:
                    print(f"{app} credentials were not checked. Continuing with the supplied settings.")
                    break
                key = correction_field(a, prefix, result, draft, ask_expiry)
            else:
                field, reason = result
                key = prefix + field
                if result == REFUSALS[7000215]:
                    reason += " " + FIELDS[key][1]
                elif result == REFUSALS[7000222] and prefix == "PARTNER_CENTER_":
                    reason = "This key has expired. Add a new Key in Partner Center App management."
                if retained_refusals is not None and field == "CLIENT_ID":
                    retained_refusals[prefix] = [reason, *ids]
                    print(f"Checking for a saved {app} replacement before starting services.")
                    break
                if retained_refusals is not None and field == "CLIENT_SECRET":
                    print(f"attention  Microsoft rejected the {app} bootstrap secret. The console may hold a newer secret.")
                    break
                if unattended:
                    if resume:
                        raise ResumeCorrection(f"{key} — {reason} Correct the saved value in guided setup.")
                    raise Problem(f"{key} — {reason} Correct the setting and retry.")
                if field == "TENANT_ID":
                    key = TENANT
                print(FIELDS[key][0], "—", reason)
                if result in (REFUSALS[700016], REFUSALS[7000215]):
                    key = correction_field(a, prefix, result, draft, ask_expiry)
            if key is None:
                continue
            if key == "swap":
                a[CLIENT], a[PARTNER] = a[PARTNER], a[CLIENT]
                if draft:
                    for name in (CLIENT, PARTNER):
                        draft.remember(name, a[name])
            elif not ask(key, a, False, edit=True, correcting=True, draft=draft, ask_expiry=ask_expiry):
                return False
            # Recheck both affected apps, even during a single-app review edit.
            if key in (TENANT, "swap"):
                pending = [p for p in APPS if p in checked or p in pending]
                break
    return True


def docker_review():
    print("Adds download.docker.com repository and enables and starts docker.service.")
    print("Packages docker-ce, docker-ce-cli, containerd.io, docker-buildx-plugin,")
    print("docker-compose-plugin and dnf-plugins-core or ca-certificates and curl.")


def review(a, root, version, adding, bundle=None, advanced=False):
    print(f"\nReview STYRIMP {version} in {root}")
    print("Console", address(a))
    print("Caddy publishes both TCP ports on all guest interfaces.")
    print("Docker may change guest firewall rules. Restrict access before proceeding.")
    print(f"Uses the images in {bundle}. No registry download." if bundle else
          "Downloads Docker Hub and Microsoft images, npm and NuGet packages.")
    print("Creates styrimp.env, certs, releases, current, backups, update and .updater.")
    print("Docker volumes hold PostgreSQL, uploads, credentials and Caddy data.")
    print("systemd units under /etc/systemd/system")
    print("  styrimp-updater and styrimp-settings (.service, .path, .timer)")
    print("  styrimp-certificate (.service, .path)")
    if adding:
        docker_review()
    keys = []
    for key in FIELDS:
        if key not in a or not relevant(key, a):
            continue
        if not advanced and key in ADVANCED and not a[key] and key != KEY:
            continue
        editable = advanced or key not in ADVANCED | AUTOMATIC or (key in (HTTPS, HTTP) and a[key] != FIELDS[key][2])
        if editable:
            keys.append(key)
        number = f"{len(keys):2}." if editable else "   "
        value = a[key]
        if key in SECRET:
            value = "entered" if value else "generate" if key == KEY else "skipped"
        print(textwrap.fill(f"{number} {FIELDS[key][0]}  {value or 'none'}", width=79))
    if not advanced:
        print("Use --advanced to change optional settings.")
        if not a["AZURE_AD_CLIENT_SECRET_EXPIRY"] or not a["PARTNER_CENTER_CLIENT_SECRET_EXPIRY"]:
            print("Record missing expiry dates in Settings > App registrations to get reminders.")
    redirects(a)
    if bool(a[PORTAL]) != bool(a[PORTAL_SECRET]):
        print(f"Customer sign-in stays off. Set both {PORTAL} and {PORTAL_SECRET}.")
    return keys


def wizard(a, root, version, adding, unattended, bundle=None, draft=None, advanced=False):
    if not unattended:
        print("Setup sends each required app's details to Microsoft for a token check as soon as you enter its secret.")
    if unattended and not a.get(MODE):
        print("attention  No certificate mode supplied. Using internal TLS for labs. Browsers will warn.")
        a[MODE] = "internal"
    checked = {}
    # In a guided answers file the two IDs may be swapped. Correct the first
    # before checking that the second is distinct.
    partner_id = None if unattended else a.pop(PARTNER, None)
    for key in FIELDS:
        if key == PARTNER and partner_id is not None:
            a[key] = partner_id
        if unattended and key == CUSTOMER and key not in a:
            continue  # Preserve older unattended configurations without this optional entry.
        if relevant(key, a):
            if key in SECTIONS and not unattended:
                print("\n" + SECTIONS[key])
            if not unattended and use_default(key, a, draft, advanced):
                continue
            if draft and not advanced and key in draft.answers and key not in ADVANCED | AUTOMATIC | SECRET:
                # The administrator chose to continue. Revalidate each saved value, including certificate files.
                a[key] = draft.answers[key]
                print(FIELDS[key][0], a[key])
            ask(key, a, unattended, draft=draft)
            if not unattended and key in ("AZURE_AD_CLIENT_SECRET", "PARTNER_CENTER_CLIENT_SECRET"):
                if not check_credentials(a, False, apps=(key.removesuffix("CLIENT_SECRET"),), draft=draft,
                                         ask_expiry=False, checked=checked):
                    raise ContinueLater
    guest.check_dns(a[HOST])
    while True:
        keys = review(a, root, version, adding, bundle, advanced or unattended)
        invalid = False
        try:
            certificate(a)
        except (Problem, OSError, ValueError, subprocess.SubprocessError) as exc:
            message = str(exc) if isinstance(exc, Problem) else "Edit the certificate file, key or password."
            if unattended:
                raise Problem(message)
            print("Invalid certificate.", message)
            invalid = True
        if draft and not unattended:
            print("cancel deletes the saved answers. To continue later press Ctrl+C instead.")
        action = "install" if unattended else input("Type install to continue, an item number to edit it, or cancel: ").lower().strip()
        # Enter alone must not throw away everything that was typed.
        while not unattended and not action:
            action = input("Type install, an item number or cancel: ").lower().strip()
        if action == "cancel":
            return False
        if action == "install" and not invalid:
            if adding and not unattended and input("Install Docker as shown? Type yes, or Enter to go back: ").strip().lower() != "yes":
                continue
            if unattended:
                return check_credentials(a, True)
            unchecked = [p for p in APPS if checked.get(p) is False]
            if unchecked:
                print("Retrying the app checks that could not finish.")
                reviewed = a.copy()
                if not check_credentials(a, False, apps=unchecked, draft=draft, ask_expiry=advanced, checked=checked):
                    raise ContinueLater
                if False in checked.values():
                    print("After installation, sign in and open Overview > Find customers to check Microsoft access.")
                if a != reviewed:
                    continue  # Corrections need fresh approval.
            return True
        if action.isdecimal() and len(action) <= 2 and 1 <= int(action) <= len(keys):
            key = keys[int(action)-1]
            previous = a[key]
            ask(key, a, False, True, draft=draft, ask_expiry=advanced)
            if previous != a[key] and key.endswith(("_ID", "_SECRET")):
                apps = [prefix for prefix in APPS if key == TENANT or key.startswith(prefix)]
                if apps and not check_credentials(a, False, apps=apps, draft=draft, ask_expiry=advanced, checked=checked):
                    raise ContinueLater
            if key == PORTAL and a[PORTAL] and not a[PORTAL_SECRET]:
                ask(PORTAL_SECRET, a, False, True, draft=draft)
            if key == HOST:
                guest.check_dns(a[HOST])
            if key == MODE:
                for dependent in (CERT, PRIVATE, PFX, PASS):
                    if relevant(dependent, a) and dependent not in a:
                        ask(dependent, a, False, draft=draft)
