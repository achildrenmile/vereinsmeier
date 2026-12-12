#!/usr/bin/env python3
"""Creates the login theme files of a club from its branding directory (UC-D-01, UC-D-03).

The branding directory is the one source: config.json (the file the web app serves) plus logo, favicon and fonts.
This script turns it into what the Keycloak theme needs:

  OUT/club.css, OUT/club.js      colours, font, logo, emblem and imprint/privacy links of the login pages
  OUT/<logo, fonts, ...>         copies of the files of the branding directory (not config.json)
  ENV_FILE                       VM_THEME_* values for the HTML mails of Keycloak and VM_THEME_VERSION (optional)

Mount OUT over /opt/keycloak/themes/vereinsmeier/login/resources/club and pass ENV_FILE to the Keycloak container.

Usage:
  login-theme.py BRANDING_DIR --out OUT [--env-file ENV_FILE] [--app-url https://app.example.org]
                 [--env-format dotenv|shell] [--theme-dir THEME] [--prune] [--check]

Cache: Keycloak serves theme files for 30 days under an address that changes only with its own version. So every address of
a theme file carries a short hash of the content as query string (?v=...): the files referenced from club.css (logo, emblem,
fonts, fonts.css) get the hash of their file, and VM_THEME_VERSION (a hash of everything the login pages load: the generated
and copied files and the theme's own css and js) goes into the "styles" and "scripts" of the theme's theme.properties. A change
of colour, logo, font or theme file therefore shows at once, without clearing a browser cache. ENV_FILE is needed for this.

Repeatable: files are written only when their content changes. With --check nothing is changed; the differences
are listed and the exit code is 1, so a deployment can notice that the login has fallen behind. Exit code 2: the
input cannot be used. Needs only Python 3 (standard library).
"""
import argparse
import difflib
import hashlib
import json
import os
import re
import shlex
import sys
import tempfile
from urllib.parse import quote, urlparse

COLORS = {  # config.json branding.colors -> CSS variable of club.css
    "brand": "--club-brand", "brandDark": "--club-brand-dark", "brandInk": "--club-brand-ink",
    "accent": "--club-accent", "bg": "--club-bg", "ink": "--club-ink", "muted": "--club-muted",
}
COLOR = re.compile(r"^(#[0-9a-fA-F]{3,8}|rgba?\([\d\s.,%]+\)|hsla?\([\d\s.,%deg]+\))$")  # as the web app accepts them
FONT = re.compile(r"^[\w\s,.'\"-]+$")
# The neutral values of the theme's own club/club.css. The generated file replaces that file, so it carries all of them:
# a variable that is missing would make the CSS that uses it invalid.
DEFAULTS = {
    "--club-brand": "#1e3a5f", "--club-brand-dark": "#15293f", "--club-brand-ink": "#fff", "--club-accent": "#1e3a5f",
    "--club-bg": "#f4f6f9", "--club-ink": "#1c2430", "--club-muted": "#6b7686",
    "--club-font": 'system-ui, -apple-system, "Segoe UI", Roboto, sans-serif',
    "--club-logo": "none", "--club-logo-display": "none", "--club-emblem": "none", "--club-emblem-display": "none",
}
RESERVED = {"config.json", "club.css", "club.js"}
MAX_FILE = 10 * 1024 * 1024


class Problem(Exception):
    pass


_warned = set()


def warn(msg):
    if msg in _warned:
        return
    _warned.add(msg)
    print("login-theme: warning: " + msg, file=sys.stderr)


def load_config(directory):
    path = os.path.join(directory, "config.json")
    try:
        with open(path, encoding="utf-8") as f:
            config = json.load(f)
    except (OSError, ValueError) as e:
        raise Problem(f"{path} cannot be read: {e}")
    if not isinstance(config, dict):
        raise Problem(f"{path} must contain a JSON object")
    return config


def obj(value):
    return value if isinstance(value, dict) else {}


def text(value):
    return value.strip() if isinstance(value, str) and value.strip() else None


def inside(base, rel):
    """The real path of rel below base, or None if it leaves base (.., absolute, links to the outside)."""
    if "\0" in rel or "\\" in rel or "://" in rel or rel.startswith("//"):
        return None
    rel = rel.lstrip("/")
    if rel.startswith("club/"):
        rel = rel[len("club/"):]
    root = os.path.realpath(base)
    full = os.path.realpath(os.path.join(root, rel))
    return full if full.startswith(root + os.sep) else None


def http_url(value, what):
    value = text(value)
    if value is None:
        return None
    parsed = urlparse(value)
    if parsed.scheme not in ("http", "https") or not parsed.netloc or re.search(r"[\s\x00-\x1f\x7f<>\"'\\]", value):
        warn(f"{what} '{value}' is not a plain http(s) address and is left out")
        return None
    return value


def short_hash(data):
    return hashlib.sha256(data).hexdigest()[:10]


def css_url(rel, versions=None):
    """url("../club/<file>?v=<hash of the file>"): the address changes when the file changes."""
    v = versions.get(rel) if versions else None
    return 'url("../club/' + quote(rel, safe="/") + (f"?v={v}" if v else "") + '")'


CSS_URL = re.compile(r"""url\(\s*(["']?)([^)"']+)\1\s*\)""")


def version_css(files, rel):
    """The copied stylesheet with every relative url(...) to a copied file followed by ?v=<hash of that file>."""
    base = os.path.dirname(rel)

    def swap(m):
        target = m.group(2).strip()
        if re.match(r"^(data:|https?:|//|/|#)", target) or "?" in target:
            return m.group(0)
        key = os.path.normpath(os.path.join(base, target)).replace(os.sep, "/")
        if key in files and key != rel:
            return f'url("{target}?v={short_hash(files[key])}")'
        return m.group(0)

    return CSS_URL.sub(swap, files[rel].decode("utf-8", "replace")).encode()


def theme_files(theme_dir):
    """What the theme itself delivers to the login pages: its own css, js and theme.properties."""
    found = {}
    if not theme_dir or not os.path.isdir(os.path.join(theme_dir, "login")):
        return found
    root = os.path.join(theme_dir, "login")
    for sub in ("resources/css", "resources/js"):
        for here, _, names in os.walk(os.path.join(root, sub)):
            for name in sorted(names):
                full = os.path.join(here, name)
                with open(full, "rb") as f:
                    found[os.path.relpath(full, root).replace(os.sep, "/")] = f.read()
    props = os.path.join(root, "theme.properties")
    if os.path.isfile(props):
        with open(props, "rb") as f:
            found["theme.properties"] = f.read()
    return found


def version_of(club_files, theme):
    h = hashlib.sha256()
    for prefix, group in (("club/", club_files), ("theme/", theme)):
        for rel in sorted(group):
            h.update(prefix.encode() + rel.encode() + b"\0" + group[rel] + b"\0")
    return h.hexdigest()[:10]


def make_css(config, rel_logo, rel_emblem, rel_sheet, versions=None):
    branding = obj(config.get("branding"))
    values = dict(DEFAULTS)
    for key, var in COLORS.items():
        value = text(obj(branding.get("colors")).get(key))
        if value is None:
            continue
        if COLOR.match(value):
            values[var] = value
        else:
            warn(f"colour {key} '{value}' is not a plain colour value and is left out")
    font = text(branding.get("fontFamily"))
    if font:
        if FONT.match(font) and font.count('"') % 2 == 0 and font.count("'") % 2 == 0:
            values["--club-font"] = font
        else:
            warn(f"fontFamily '{font}' contains characters that are not allowed and is left out")
    if rel_logo:
        values["--club-logo"], values["--club-logo-display"] = css_url(rel_logo, versions), "block"
    if rel_emblem:
        values["--club-emblem"], values["--club-emblem-display"] = css_url(rel_emblem, versions), "block"
    lines = ["/* Generated by deploy/branding/login-theme.py from config.json. Do not edit; run the script again. */"]
    if rel_sheet:
        lines.append("@import " + css_url(rel_sheet, versions) + ";")
    lines.append(":root {")
    lines.extend(f"  {var}: {value};" for var, value in values.items())
    lines.append("}")
    return "\n".join(lines) + "\n"


def make_js(config):
    links = {"imprintUrl": http_url(config.get("imprintUrl"), "imprintUrl"), "privacyUrl": http_url(config.get("privacyUrl"), "privacyUrl")}
    # ensure_ascii escapes everything outside ASCII; < > & are escaped so the file is safe inside any page.
    body = json.dumps(links, ensure_ascii=True).replace("<", "\\u003c").replace(">", "\\u003e").replace("&", "\\u0026")
    return ("// Generated by deploy/branding/login-theme.py from config.json. Do not edit; run the script again.\n"
            f"window.vereinsmeierClub = {body};\n")


def make_env(config, app_url, rel_logo_web, rel_emblem_web, fmt, version=None):
    branding = obj(config.get("branding"))
    colors = obj(branding.get("colors"))
    brand = text(colors.get("brand"))
    accent = text(colors.get("accent")) or brand
    values = {
        "VM_THEME_CLUB_NAME": text(config.get("clubName")),
        "VM_THEME_BRAND": brand if brand and COLOR.match(brand) else None,
        "VM_THEME_ACCENT": accent if accent and COLOR.match(accent) else None,
        "VM_THEME_IMPRINT_URL": http_url(config.get("imprintUrl"), "imprintUrl"),
        "VM_THEME_PRIVACY_URL": http_url(config.get("privacyUrl"), "privacyUrl"),
        "VM_THEME_APP_URL": app_url,
        "VM_THEME_VERSION": version,
        "VM_THEME_LOGO_URL": (app_url.rstrip("/") + "/club/" + quote(rel_logo_web, safe="/")) if app_url and rel_logo_web else None,
        "VM_THEME_EMBLEM_URL": (app_url.rstrip("/") + "/club/" + quote(rel_emblem_web, safe="/")) if app_url and rel_emblem_web else None,
    }
    lines = []
    for key in sorted(values):
        value = values[key]
        if value is None:
            continue
        if re.search(r"[\x00-\x1f\x7f]", value):
            raise Problem(f"{key} contains a control character")
        lines.append(f"{key}={shlex.quote(value) if fmt == 'shell' else value}")
    return "\n".join(lines) + "\n"


def collect_files(directory):
    """Relative names of the files to copy: everything but config.json, hidden files and links to the outside."""
    root = os.path.realpath(directory)
    found = {}
    for here, dirs, files in os.walk(root):
        dirs[:] = sorted(d for d in dirs if not d.startswith("."))
        for name in sorted(files):
            if name.startswith("."):
                continue
            full = os.path.join(here, name)
            rel = os.path.relpath(full, root)
            if rel in RESERVED:
                if rel != "config.json":
                    warn(f"{rel} in the branding directory is ignored; the script generates it")
                continue
            real = os.path.realpath(full)
            if not real.startswith(root + os.sep) or not os.path.isfile(real):
                warn(f"{rel} leads out of the branding directory and is not copied")
                continue
            if os.path.getsize(real) > MAX_FILE:
                warn(f"{rel} is larger than 10 MB and is not copied")
                continue
            with open(real, "rb") as f:
                found[rel.replace(os.sep, "/")] = f.read()
    return found


def write_atomic(path, data):
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    fd, tmp = tempfile.mkstemp(dir=os.path.dirname(path) or ".", prefix=".login-theme-")
    try:
        with os.fdopen(fd, "wb") as f:
            f.write(data)
        os.chmod(tmp, 0o644)
        os.replace(tmp, path)
    except BaseException:
        if os.path.exists(tmp):
            os.unlink(tmp)
        raise


def stale_files(out, wanted):
    found = []
    for here, _, files in os.walk(out):
        for name in files:
            rel = os.path.relpath(os.path.join(here, name), out).replace(os.sep, "/")
            if rel not in wanted:
                found.append(rel)
    return sorted(found)


def main(argv=None):
    ap = argparse.ArgumentParser(description="Creates club.css, club.js and the VM_THEME_* values from a branding directory.")
    ap.add_argument("branding_dir")
    ap.add_argument("--out", required=True, help="directory that is mounted over the theme's resources/club")
    ap.add_argument("--env-file", help="where to write the VM_THEME_* values for the Keycloak mail theme")
    ap.add_argument("--app-url", help="public address of the app, e.g. https://app.example.org (logo and link in mails)")
    ap.add_argument("--env-format", choices=("dotenv", "shell"), default="dotenv")
    ap.add_argument("--theme-dir", default=os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "keycloak", "themes", "vereinsmeier"),
                    help="the theme (default: the one of this repository); its css and js go into VM_THEME_VERSION")
    ap.add_argument("--prune", action="store_true", help="delete files in OUT that the branding directory no longer has")
    ap.add_argument("--check", action="store_true", help="change nothing, list differences, exit 1 if there are any")
    args = ap.parse_args(argv)

    try:
        if not os.path.isdir(args.branding_dir):
            raise Problem(f"{args.branding_dir} is not a directory")
        app_url = http_url(args.app_url, "--app-url") if args.app_url else None
        config = load_config(args.branding_dir)
        branding = obj(config.get("branding"))

        def local(value, what):
            value = text(value)
            if value is None:
                return None, None
            real = inside(args.branding_dir, value)
            if real is None or not os.path.isfile(real):
                warn(f"{what} '{value}' is not a file inside the branding directory and is left out")
                return None, None
            return os.path.relpath(real, os.path.realpath(args.branding_dir)).replace(os.sep, "/"), value

        rel_logo, _ = local(branding.get("logo"), "branding.logo")
        rel_emblem, _ = local(branding.get("emblem"), "branding.emblem")
        rel_sheet, _ = local(branding.get("stylesheet"), "branding.stylesheet")

        copied = collect_files(args.branding_dir)
        for rel in [r for r in copied if r.lower().endswith(".css")]:
            copied[rel] = version_css(copied, rel)  # fonts and images referenced by a copied stylesheet get ?v=
        versions = {rel: short_hash(data) for rel, data in copied.items()}
        wanted = {"club.css": make_css(config, rel_logo, rel_emblem, rel_sheet, versions).encode(), "club.js": make_js(config).encode()}
        wanted.update(copied)
        theme = theme_files(args.theme_dir)
        if not theme and args.env_file:
            warn(f"theme not found at {args.theme_dir}: VM_THEME_VERSION covers the club files only (use --theme-dir)")
        env = make_env(config, app_url, rel_logo, rel_emblem, args.env_format, version_of(wanted, theme)).encode() if args.env_file else None
    except Problem as e:
        print(f"login-theme: {e}", file=sys.stderr)
        return 2

    targets = {os.path.join(args.out, rel): data for rel, data in wanted.items()}
    if env is not None:
        targets[args.env_file] = env

    differences, written, unchanged = [], 0, 0
    for path, data in sorted(targets.items()):
        try:
            with open(path, "rb") as f:
                current = f.read()
        except FileNotFoundError:
            current = None
        if current == data:
            unchanged += 1
            continue
        if args.check:
            differences.append(f"missing:   {path}" if current is None else f"differs:   {path}")
            if current is not None and (path.endswith((".css", ".js", ".env")) or path == args.env_file):
                diff = difflib.unified_diff(current.decode("utf-8", "replace").splitlines(), data.decode("utf-8", "replace").splitlines(),
                                            "present", "expected", lineterm="", n=0)
                differences.extend("           " + line for line in list(diff)[2:12])
        else:
            write_atomic(path, data)
            written += 1
            print(f"login-theme: wrote {path}")

    stale = stale_files(args.out, set(wanted)) if os.path.isdir(args.out) else []
    for rel in stale:
        path = os.path.join(args.out, rel)
        if args.check:
            differences.append(f"stale:     {path} (not in the branding directory; remove it or run with --prune)")
        elif args.prune:
            os.unlink(path)
            print(f"login-theme: removed {path}")
        else:
            warn(f"{path} is not in the branding directory (use --prune to remove it)")

    if args.check:
        if differences:
            print("login-theme: the login theme differs from the branding directory:")
            print("\n".join(differences))
            return 1
        print(f"login-theme: up to date ({unchanged} files)")
        return 0
    print(f"login-theme: {written} written, {unchanged} unchanged")
    return 0


if __name__ == "__main__":
    sys.exit(main())
