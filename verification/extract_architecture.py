#!/usr/bin/env python3
"""Transcribe architecture facts from the repository into Lean.

Reads every .csproj under src/ and tests/, the C# sources under src/ and the `dotnet publish` commands of
tools/publish-windows.ps1, and writes
verification/lean/EveProxy/Extracted.lean. The script only records what it finds; the Lean files
decide whether the facts conform to the design (EveProxy/Conformance.lean). A fact that cannot be
found is recorded as absent, so a refactor that removes a guard fails a named Lean rule.

Usage:
    python verification/extract_architecture.py          # regenerate the Lean facts
    python verification/extract_architecture.py --check  # fail if the committed facts are stale
"""
from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "verification" / "lean" / "EveProxy" / "Extracted.lean"
UI_PACKAGES = {"WPF-UI"}


class ExtractionError(Exception):
    pass


# --------------------------------------------------------------------------- C# text helpers

def mask(text: str) -> str:
    """Blank out comments and the contents of string and char literals, keeping offsets and delimiters.

    Braces, parentheses and semicolons that remain are code, so they can be matched reliably.
    """
    out = list(text)
    i, n = 0, len(text)

    def blank(a: int, b: int) -> None:
        for k in range(a, b):
            if out[k] != "\n":
                out[k] = " "

    while i < n:
        c = text[i]
        if text.startswith("//", i):
            j = text.find("\n", i)
            j = n if j < 0 else j
            blank(i, j)
            i = j
        elif text.startswith("/*", i):
            j = text.find("*/", i + 2)
            j = n if j < 0 else j + 2
            blank(i, j)
            i = j
        elif text.startswith('"""', i):
            j = text.find('"""', i + 3)
            j = n if j < 0 else j + 3
            blank(i + 3, j - 3)
            i = j
        elif c in "$@" or c == '"':
            # Prefixes: @"..." verbatim, $"..." interpolated, $@"..." / @$"..." both.
            k = i
            verbatim = interpolated = False
            while k < n and text[k] in "$@":
                verbatim |= text[k] == "@"
                interpolated |= text[k] == "$"
                k += 1
            if k >= n or text[k] != '"' or (k > i and text[i - 1:i].isalnum()):
                i += 1
                continue
            i = _skip_string(text, k + 1, verbatim, interpolated, blank)
        elif c == "'":
            j = i + 1
            while j < n and text[j] != "'":
                j += 2 if text[j] == "\\" else 1
            blank(i + 1, j)
            i = j + 1
        else:
            i += 1
    return "".join(out)


def _skip_string(text: str, start: int, verbatim: bool, interpolated: bool, blank) -> int:
    """Return the index after the closing quote of a string literal whose body starts at `start`."""
    i, n = start, len(text)
    while i < n:
        c = text[i]
        if verbatim and c == '"' and text[i + 1:i + 2] == '"':
            i += 2
        elif not verbatim and c == "\\":
            i += 2
        elif c == '"':
            blank(start, i)
            return i + 1
        elif interpolated and c == "{" and text[i + 1:i + 2] == "{":
            i += 2
        elif interpolated and c == "{":
            depth, i = 1, i + 1
            while i < n and depth:
                if text[i] == '"':
                    i = _skip_string(text, i + 1, False, False, lambda a, b: None)
                    continue
                depth += {"{": 1, "}": -1}.get(text[i], 0)
                i += 1
        else:
            i += 1
    raise ExtractionError("unterminated string literal")


def squash(text: str) -> str:
    return re.sub(r"\s+", " ", text).strip()


def member_body(text: str, signature: str, where: str) -> str:
    """Source of the member whose declaration matches `signature`: a block body or an `=>` expression."""
    masked = mask(text)
    m = re.search(signature, masked)
    if not m:
        raise ExtractionError(f"{where}: declaration not found: {signature}")
    i = m.end()
    depth = 0
    while i < len(masked):  # finish the parameter list
        ch = masked[i]
        if ch == "(":
            depth += 1
        elif ch == ")":
            if depth == 0:
                i += 1
                break
            depth -= 1
        i += 1
    rest = masked[i:]
    arrow = re.match(r"\s*=>", rest)
    if arrow:
        start = i + arrow.end()
        depth = 0
        for j in range(start, len(masked)):
            ch = masked[j]
            if ch in "({[":
                depth += 1
            elif ch in ")}]":
                depth -= 1
            elif ch == ";" and depth == 0:
                return text[start:j]
        raise ExtractionError(f"{where}: unterminated expression body")
    open_brace = masked.find("{", i)
    depth = 0
    for j in range(open_brace, len(masked)):
        if masked[j] == "{":
            depth += 1
        elif masked[j] == "}":
            depth -= 1
            if depth == 0:
                return text[open_brace + 1:j]
    raise ExtractionError(f"{where}: unterminated block body")


def call_args(text: str, start: int) -> list[str]:
    """Top-level arguments of the call whose opening parenthesis is at `start`."""
    masked = mask(text)
    depth, args, current = 0, [], start + 1
    for j in range(start, len(masked)):
        ch = masked[j]
        if ch in "([{":
            depth += 1
        elif ch in ")]}":
            depth -= 1
            if depth == 0:
                args.append(text[current:j])
                return [squash(a) for a in args]
        elif ch == "," and depth == 1:
            args.append(text[current:j])
            current = j + 1
    raise ExtractionError("unterminated call")


def csharp_string(literal: str) -> str:
    """Value of a regular C# string literal body (without quotes)."""
    return re.sub(r"\\(.)", lambda m: {"n": "\n", "t": "\t", "\\": "\\", '"': '"', "'": "'"}.get(m.group(1), m.group(1)), literal)


def read(rel: str) -> str:
    path = ROOT / rel
    if not path.exists():
        raise ExtractionError(f"missing source file {rel}")
    return path.read_text(encoding="utf-8-sig")


# --------------------------------------------------------------------------- projects

def projects() -> list[dict]:
    found = []
    for role, folder in (("product", "src"), ("harness", "tests")):
        for csproj in sorted((ROOT / folder).glob("*/*.csproj")):
            found.append(project(role, csproj))
    return found


def project(role: str, path: Path) -> dict:
    root = ET.parse(path).getroot()

    def values(tag: str) -> list[str]:
        return [e.text.strip() for e in root.iter(tag) if e.text and e.text.strip()]

    frameworks = [f for v in values("TargetFramework") + values("TargetFrameworks") for f in v.split(";") if f]
    flag = lambda tag: any(v.lower() == "true" for v in values(tag))
    packages = sorted(e.get("Include") for e in root.iter("PackageReference") if e.get("Include"))
    references = []
    for e in root.iter("ProjectReference"):
        target = (path.parent / e.get("Include").replace("\\", "/")).resolve()
        references.append(target.stem)
    linked = []
    for e in root.iter("Compile"):
        include = (e.get("Include") or "").replace("\\", "/")
        if include.startswith(".."):
            linked.append((path.parent / include).resolve().relative_to(ROOT).as_posix())
    versions = values("Version")
    return {
        "name": path.stem,
        "role": role,
        "windowsOnly": bool(frameworks) and all(f.endswith("-windows") for f in frameworks),
        "usesUi": flag("UseWPF") or flag("UseWindowsForms") or any(p in UI_PACKAGES for p in packages),
        "hostsHttp": any(e.get("Include") == "Microsoft.AspNetCore.App" for e in root.iter("FrameworkReference")),
        "packages": packages,
        "references": sorted(references),
        "linkedSources": sorted(linked),
        "version": versions[0] if versions else None,
    }


# --------------------------------------------------------------------------- deployment

DOTNET_SEARCH = {"AppLocal": "appLocal", "AppRelative": "appRelative",
                 "EnvironmentVariable": "environmentVariable", "Global": "global"}


def deployments() -> list[dict]:
    """The `dotnet publish` commands of the release packaging script, one per published project."""
    found = []
    for line in read("tools/publish-windows.ps1").splitlines():
        match = re.match(r"\s*dotnet publish src/([\w.]+)/\1\.csproj\s(.*)$", line)
        if not match:
            continue
        name, rest = match.groups()
        props = dict(re.findall(r"-p:(\w+)=(\S+)", rest))

        def flag(key: str) -> bool:
            value = props.get(key, "").lower()
            if value not in ("true", "false"):
                raise ExtractionError(f"publish of {name} must set -p:{key}=true or false")
            return value == "true"

        search = []
        for value in filter(None, props.get("AppHostDotNetSearch", "").split(";")):
            if value not in DOTNET_SEARCH:
                raise ExtractionError(f"publish of {name}: unknown AppHostDotNetSearch value {value}")
            search.append(DOTNET_SEARCH[value])
        relative = props.get("AppHostRelativeDotNet")
        found.append({
            "project": name,
            "selfContained": flag("SelfContained"),
            "singleFile": flag("PublishSingleFile"),
            "search": search,
            "relative": re.split(r"[\\/]", relative) if relative else [],
        })
    if not found:
        raise ExtractionError("no dotnet publish command found in tools/publish-windows.ps1")
    return found


# --------------------------------------------------------------------------- security facts

LOOPBACK_EXPRESSIONS = {"IPAddress.Loopback", "IPAddress.IPv6Loopback", '"127.0.0.1"', '"localhost"', '"[::1]"'}


def listeners() -> list[dict]:
    sites = []
    for path in sorted((ROOT / "src").rglob("*.cs")):
        if {"bin", "obj"} & set(path.parts):
            continue
        rel = path.relative_to(ROOT).as_posix()
        text = path.read_text(encoding="utf-8-sig")
        masked = mask(text)
        for api, pattern in (("Kestrel.Listen", r"\.Listen\("), ("TcpListener", r"\bnew TcpListener\("),
                             ("Kestrel.ListenAnyIP", r"\bListenAnyIP\("), ("Kestrel.ListenLocalhost", r"\bListenLocalhost\("),
                             ("UseUrls", r"\bUseUrls\("), ("HttpListener", r"\bnew HttpListener\("), ("Socket.Bind", r"\.Bind\(")):
            for m in re.finditer(pattern, masked):
                args = call_args(text, m.end() - 1)
                if api == "Kestrel.ListenLocalhost":
                    address = "loopback"
                elif api in ("Kestrel.Listen", "TcpListener") and args and args[0] in LOOPBACK_EXPRESSIONS:
                    address = "loopback"
                else:
                    address = args[0] if args and args[0] else api
                sites.append({"file": rel, "api": api, "address": address})
    settings = read("src/EveProxy.Core/Settings.cs")
    m = re.search(r'\[server\]\\nhost = \\"([^\\"]*)\\"', settings)
    host = m.group(1) if m else "not found"
    sites.append({"file": "src/EveProxy.Core/Settings.cs", "api": "engine.toml [server] host",
                  "address": "loopback" if host == "127.0.0.1" else host})
    return sites


def admission() -> list[tuple[str, int]]:
    body = member_body(read("src/EveProxy.Gateway/GatewayInfrastructure.cs"),
                       r"\bTask<bool> CheckLocalAccessAsync\(", "CheckLocalAccessAsync")
    order = []
    for m in re.finditer(r"if \((.*?)\)\s*\{\s*await OpenAiSse\.WriteErrorAsync\(context, (\d+),", squash(body)):
        condition, status = m.group(1).strip(), int(m.group(2))
        kind = {"!IsAuthorizedBearer(context, apiKey)": "bearer",
                'context.Request.Headers.ContainsKey("Origin")': "origin",
                "!ready": "ready"}.get(condition)
        if kind is None:
            raise ExtractionError(f"CheckLocalAccessAsync: unrecognized check `{condition}`")
        order.append((kind, status))
    return order


REQUEST_USES = [r"context\.Request\.", r"context\.Response\.", r"\bErrorAsync\(", r"\bChunkAsync\(",
                r"WriteAsJsonAsync\(", r"JsonDocument\.ParseAsync\("]


def gateway_handlers() -> list[dict]:
    handlers = []
    for path in sorted((ROOT / "src" / "EveProxy.Gateway").glob("*.cs")):
        text = path.read_text(encoding="utf-8-sig")
        for cls in re.findall(r"\bclass (\w+)\s*:\s*ILocalGateway\b", mask(text)):
            try:
                body = member_body(text, r"\bTask HandleAsync\(HttpContext context", cls)
            except ExtractionError:
                handlers.append({"gateway": cls, "guardedFirst": False, "checksLocalKey": False, "checksReady": False})
                continue
            masked = mask(body)
            guard = re.search(r"if \(!await GatewayHost\.CheckLocalAccessAsync\(", masked)
            first_use = min((m.start() for p in REQUEST_USES for m in re.finditer(p, masked)), default=len(masked))
            args = call_args(body, guard.end() - 1) if guard else []
            ends_with_return = bool(guard) and re.match(r"\s*\)\s*return\s*;", masked[_call_end(masked, guard.end() - 1):]) is not None
            handlers.append({
                "gateway": cls,
                "guardedFirst": bool(guard) and guard.start() < first_use and ends_with_return,
                "checksLocalKey": len(args) > 1 and args[1] == "settings.ApiKey",
                "checksReady": len(args) > 2 and args[2] == "ready",
            })
    return handlers


def _call_end(masked: str, start: int) -> int:
    depth = 0
    for j in range(start, len(masked)):
        if masked[j] == "(":
            depth += 1
        elif masked[j] == ")":
            depth -= 1
            if depth == 0:
                return j + 1
    raise ExtractionError("unterminated call")


def engine_requests() -> list[dict]:
    text = read("src/EveProxy/EngineHost.cs")
    requests = []
    for m in re.finditer(r"\bRequest\(HttpMethod\.\w+,", mask(text)):
        args = call_args(text, m.start() + len("Request"))
        literals = re.findall(r'"((?:[^"\\]|\\.)*)"', args[1])
        admin = len(args) > 2 and args[2] in ("true", "admin: true")
        requests.append({"paths": literals, "credential": "adminJwt" if admin else "localApiKey"})
    return requests


def engine_config() -> dict:
    settings = read("src/EveProxy.Core/Settings.cs")
    engine = read("src/EveProxy/EngineHost.cs")
    cors = re.search(r"cors_origins = \[([^\]]*)\]", settings)
    password = re.search(r'password_hash = \\"([^\\"]*)\\"', settings)
    secret = re.search(r"secret = Convert\.ToHexString\(RandomNumberGenerator\.GetBytes\((\d+)\)\)", squash(engine))
    key = re.search(r'NewKey\(\) => "[^"]*" \+ Convert\.ToHexString\(RandomNumberGenerator\.GetBytes\((\d+)\)\)', squash(settings))
    jwt_mapping = re.search(r'AuthenticationHeaderValue\("Bearer", admin \? AdminToken\.Create\(secret\) : active\.ApiKey\)', squash(engine))
    admin_routes = []
    for path in sorted((ROOT / "src" / "EveProxy.Gateway").glob("*.cs")):
        admin_routes += [s for s in re.findall(r'"(/admin[^"]*)"', path.read_text(encoding="utf-8-sig"))]
    return {
        "corsOrigins": [v.strip() for v in cors.group(1).split(",") if v.strip()] if cors else ["not found"],
        "adminPasswordHash": password.group(1) if password else "",
        "adminSecretBytes": int(secret.group(1)) if secret else 0,
        "apiKeyBytes": int(key.group(1)) if key else 0,
        "gatewayAdminRoutes": admin_routes,
        "adminFlagSelectsJwt": jwt_mapping is not None,
    }


# --------------------------------------------------------------------------- update facts

def update_guards() -> dict:
    package = read("src/EveProxy.Core/UpdatePackage.cs")
    service = read("src/EveProxy/UpdateService.cs")
    updater = read("src/EveProxy.Updater/Program.cs")
    storage = read("src/EveProxy/PrivateStorage.cs")
    engine = read("src/EveProxy/EngineHost.cs")
    within = squash(member_body(package, r"\bbool Within\(", "Within"))
    validate = squash(member_body(package, r"\bvoid ValidateInstall\(", "ValidateInstall"))
    rejected = re.search(r"if \((.*)\) throw new IOException\(", validate)
    condition = rejected.group(1) if rejected else ""
    install = squash(member_body(package, r"\bTask InstallAsync\(", "InstallAsync"))
    prepare = squash(member_body(service, r"\bTask<string> PrepareAsync\(", "PrepareAsync"))
    has = lambda pattern, text: re.search(pattern, text) is not None
    first = lambda a, b, text: has(a, text) and has(b, text) and re.search(a, text).start() < re.search(b, text).start()
    root_name = lambda pattern, text: (re.search(pattern, squash(text)) or [None, ""])[1]
    return {
        "withinAppendsSeparator": has(r"Path\.GetFullPath\(child\)\.StartsWith\(Path\.TrimEndingDirectorySeparator\(Path\.GetFullPath\(parent\)\) \+ Path\.DirectorySeparatorChar", within),
        "withinIgnoresCase": has(r"StringComparison\.OrdinalIgnoreCase", within),
        "rejectsRoot": has(r"Path\.GetPathRoot\(target\) == Path\.TrimEndingDirectorySeparator\(target\)", condition),
        "rejectsGit": has(r'Directory\.Exists\(Path\.Combine\(target, "\.git"\)\)', condition) and has(r'File\.Exists\(Path\.Combine\(target, "\.git"\)\)', condition),
        # The program under one of the release names this build knows (UpdateProduct.Known), or a single fixed name.
        "requiresExecutable": has(r"!File\.Exists\(Path\.Combine\(target, Executable\)\)", condition)
                              or has(r"!UpdateProduct\.Known\.Any\(p => File\.Exists\(Path\.Combine\(target, p\.Executable\)\)\)", condition),
        "rejectsSame": has(r"target\.Equals\(session, StringComparison\.OrdinalIgnoreCase\)", condition),
        "rejectsTargetInSession": has(r"\bWithin\(target, session\)", condition),
        "rejectsSessionInTarget": has(r"\bWithin\(session, target\)", condition),
        "refusesLinks": has(r"NoLinks\(target\); NoLinks\(session\);", validate),
        "rejectsDataInInstall": has(r"if \(UpdatePackage\.Within\(PrivateStorage\.Root, install\) \|\|", prepare),
        "rejectsDataIsInstall": has(r"Path\.GetFullPath\(PrivateStorage\.Root\)\.Equals\(install, StringComparison\.OrdinalIgnoreCase\)\) throw new IOException\(", prepare),
        "installValidatesFirst": install.startswith("TimeSpan effectiveRetry") and first(r"ValidateInstall\(target, Path\.GetDirectoryName\(staged\)!\);", r"File\.|Directory\.", install),
        "updaterValidatesFirst": first(r"UpdatePackage\.ValidateInstall\(plan\.InstallDirectory, plan\.SessionDirectory\);", r"UpdatePackage\.InstallAsync\(", squash(updater)),
        "settingsFile": root_name(r'SettingsPath => Path\.Combine\(Root, "([^"]+)"\)', storage),
        "updatesDir": root_name(r'Cache => Path\.Combine\(PrivateStorage\.Root, "([^"]+)"\)', service),
        "runtimeDir": root_name(r'runDirectory = Path\.Combine\(PrivateStorage\.Root, "([^"]+)", Guid\.NewGuid\(\)\.ToString\("N"\)\)', engine),
        "sessionUnderData": has(r'string session = Path\.Combine\(Cache, Guid\.NewGuid\(\)\.ToString\("N"\)\);', prepare),
        "runtimeUnderData": has(r'runDirectory = Path\.Combine\(PrivateStorage\.Root, "[^"]+", Guid\.NewGuid\(\)\.ToString\("N"\)\)', squash(engine)),
    }


def expand_alternatives(alternatives: str) -> list[str]:
    names = []
    for alt in alternatives.split("|"):
        m = re.fullmatch(r"([A-Za-z]+)(?:\[([^\]]+)\])?", alt)
        if not m:
            raise ExtractionError(f"unsupported device-name pattern `{alt}`")
        prefix, cls = m.group(1), m.group(2)
        if cls is None:
            names.append(prefix.upper())
            continue
        chars, i = [], 0
        while i < len(cls):
            if i + 2 < len(cls) and cls[i + 1] == "-":
                chars += [chr(c) for c in range(ord(cls[i]), ord(cls[i + 2]) + 1)]
                i += 3
            else:
                chars.append(cls[i])
                i += 1
        names += [prefix.upper() + c for c in chars]
    return names


def zip_rules() -> dict:
    package = read("src/EveProxy.Core/UpdatePackage.cs")
    manifest = squash(read("src/EveProxy.Core/UpdateManifest.cs"))
    entries = squash(member_body(package, r"\bList<\(ZipArchiveEntry Entry, string Relative\)> ReadEntries\(", "ReadEntries"))
    relative = squash(member_body(package, r"\bvoid CheckRelative\(", "CheckRelative"))
    # Every path that reaches the file system goes through CheckRelative: the entries of the full package and of
    # each component package (ReadEntries), and the manifest paths that are read from the installation.
    routed = (
        "CheckRelative(relative);" in entries
        and all(re.search(r"var files = ReadEntries\(archive, version(, [^;]*)?\);", squash(member_body(package, rf"\bvoid {m}\(", m)))
                for m in ("ExtractVerified", "ExtractComponent"))
        and "UpdatePackage.CheckRelative(file.Name);" in manifest
    )
    loop = re.search(r"foreach \(string part in relative\.Split\('/'\)\) if \((.*?)\) throw new InvalidDataException", relative)
    checks = loop.group(1) if loop and routed else ""
    chars = re.search(r'c < (\d+) \|\| "((?:[^"\\]|\\.)*)"\.Contains\(c\)', checks)
    reserved = re.search(r'Regex\.IsMatch\(part, @"\^\(([^)]*)\)\(\\\.\|\$\)"', checks)
    return {
        "forbidden": list(csharp_string(chars.group(2))) if chars else [],
        "controlBelow": int(chars.group(1)) if chars else 0,
        "reserved": expand_alternatives(reserved.group(1)) if reserved else [],
        "rejectsEmpty": "part.Length == 0" in checks,
        "rejectsDotNames": 'part is "." or ".."' in checks,
        "rejectsTrailingDot": "part.EndsWith('.')" in checks,
        "rejectsTrailingSpace": "part.EndsWith(' ')" in checks,
        "normalizesBackslash": "string name = entry.FullName.Replace('\\\\', '/');" in entries,
    }


# --------------------------------------------------------------------------- domain & gateway invariants

def _string_set(text: str, field: str) -> list[str]:
    m = re.search(rf"\b{field}\s*=\s*new\([^)]*\)\s*\{{([^}}]*)\}}", text)
    if not m:
        return []
    return [csharp_string(s) for s in re.findall(r'"((?:[^"\\]|\\.)*)"', m.group(1))]


def channel_facts() -> dict:
    window = read("src/EveProxy/MainWindow.xaml.cs")
    settings = read("src/EveProxy.Core/Settings.cs")
    switch_body = squash(member_body(window, r"\bvoid Provider_SelectionChanged\(", "Provider_SelectionChanged"))
    assigns = re.findall(r"\bcandidate\.(\w+)\s*=", switch_body)
    renders = squash(member_body(settings, r"\bstring Render\(", "EngineConfig.Render"))
    consts = dict(re.findall(r'\b(\w+)\s*=\s*"([^"]+)"', settings))
    order_match = re.search(r"\bDefaultOrder\s*\{\s*get;\s*\}\s*=\s*Array\.AsReadOnly\(new\[\]\s*\{([^}]*)\}\)", settings)
    default_order = [consts.get(tok.strip(), tok.strip()) for tok in order_match.group(1).split(",") if tok.strip()] if order_match else []
    return {
        "switchOnlySetsProvider": (
            "var candidate = Clone();" in switch_body
            and "Save(candidate);" in switch_body
            and assigns == ["Provider"]
            and "candidate.Accounts" not in switch_body
        ),
        "switchClearsStartFailure": (
            "poolStatus = null;" in switch_body
            and "startFailure = null;" in switch_body
            and "CancelStartRetry();" in switch_body
        ),
        "engineRendersOnlyDeepSeek": (
            "foreach (var a in settings.Accounts.Where(a => a.Enabled && a.Provider == Providers.DeepSeek))" in renders
            and renders.count("settings.Accounts") == 1
        ),
        "defaultOrder": default_order,
    }


def gateway_security_facts() -> dict:
    infra = read("src/EveProxy.Gateway/GatewayInfrastructure.cs")
    oauth = read("src/EveProxy.Gateway/LoopbackOAuth.cs")
    create_client = squash(member_body(infra, r"\bHttpClient CreateClient\(", "GatewayHttp.CreateClient"))
    build_server = squash(member_body(infra, r"\bWebApplication BuildLoopbackServer\(", "GatewayHost.BuildLoopbackServer"))
    bearer = squash(member_body(infra, r"\bbool IsAuthorizedBearer\(", "GatewayHost.IsAuthorizedBearer"))
    callback = squash(member_body(oauth, r"\bTask<TResult> RunCallbackServerAsync<TResult>\(", "LoopbackOAuth.RunCallbackServerAsync"))
    return {
        "httpDisablesAutoRedirect": "AllowAutoRedirect = false" in create_client,
        "httpDisablesCookies": "UseCookies = false" in create_client,
        "kestrelClearsLogging": "builder.Logging.ClearProviders();" in build_server,
        "kestrelHidesServerHeader": "options.AddServerHeader = false;" in build_server,
        "bearerUsesFixedTimeEquals": "CryptographicOperations.FixedTimeEquals(supplied, expected)" in bearer,
        "oauthUsesLoopbackServer": "GatewayHost.BuildLoopbackServer(port," in callback,
        "oauthZeroBodyLimit": "maxRequestBodySize: 0" in callback,
        "oauthNoStoreHeader": 'context.Response.Headers.CacheControl = "no-store";' in callback,
        "oauthFrameAncestorsNone": "frame-ancestors 'none'" in callback,
        "oauthChecksGetMethod": 'context.Request.Method != "GET"' in callback,
        "oauthChecksExactPath": "context.Request.Path != callbackPath" in callback,
        "oauthChecksStateFixedTime": "!CryptographicOperations.FixedTimeEquals(supplied, expectedBytes)" in callback,
    }


def isolation_facts() -> dict:
    settings = read("src/EveProxy.Core/Settings.cs")
    redact = squash(member_body(settings, r"\bstring Redact\(", "LogRedactor.Redact"))
    secrets_stmt = re.search(r"var secrets = (.*?);", redact)
    expr = secrets_stmt.group(1) if secrets_stmt else ""
    fields = []
    for arr in re.findall(r"new\[\]\s*\{([^}]*)\}", expr):
        for item in arr.split(","):
            tok = item.strip()
            if tok.startswith("a.") or tok.startswith("settings."):
                fields.append(tok.split(".", 1)[1])
            elif tok:
                fields.append(tok)
    hides_unknown = all(tok in redact for tok in ("bearer", "access_token", "refresh_token", "authorization", "jwt_secret"))
    return {
        "codeBuddyLoginHosts": _string_set(settings, "CodeBuddyLoginHosts"),
        "workBuddyLoginHosts": _string_set(settings, "WorkBuddyLoginHosts"),
        "workBuddyExtraDomains": _string_set(settings, "WorkBuddyAdditionalCredentialDomains"),
        "redactedFields": fields,
        "redactorSortsLongestFirst": ".OrderByDescending(s => s.Length)" in redact,
        "redactorHidesUnknownAuthLines": hides_unknown,
    }


def update_lookup_facts() -> dict:
    lookup = read("src/EveProxy.Core/UpdateLookup.cs")
    origin = squash(member_body(lookup, r"\bUri Origin\(", "UpdateLookup.Origin"))
    size = squash(member_body(lookup, r"\bTask<long\?> SizeAsync\(", "UpdateLookup.SizeAsync"))
    return {
        "defaultOriginIsHttpsGitHub": 'public static readonly Uri GitHub = new("https://github.com/");' in lookup,
        "overrideRequiresLoopbackNoUserInfo": (
            'uri.Scheme is not ("http" or "https")' in origin
            and "!uri.IsLoopback" in origin
            and "uri.UserInfo.Length > 0" in origin
        ),
        "redirectRejectsUserInfo": "uri.UserInfo.Length > 0" in size,
        "redirectNonLoopbackRequiresHttpsNoLoopback": (
            'loopbackOrigin ? uri.Scheme is not ("http" or "https") || !uri.IsLoopback : uri.Scheme != "https" || uri.IsLoopback' in size
        ),
    }


def buddy_pool_facts() -> dict:
    settings = read("src/EveProxy.Core/Settings.cs")
    product = read("src/EveProxy.Gateway/BuddyProduct.cs")
    buddy_gw = read("src/EveProxy.Gateway/BuddyGateway.cs")
    grok_gw = read("src/EveProxy.Gateway/GrokGateway.cs")
    qy_gw = read("src/EveProxy.Gateway/QingyanGateway.cs")
    window = read("src/EveProxy/MainWindow.xaml.cs")
    validate = squash(member_body(settings, r"\bvoid Validate\(", "Settings.Validate"))
    pool_opt = squash(member_body(window, r"\bvoid BuddyPoolOption_Changed\(", "BuddyPoolOption_Changed"))
    return {
        "poolOffEnforcesSingleAcrossBothBuddy": (
            "if (!BuddyPool) foreach (string buddy in new[] { Providers.CodeBuddy, Providers.WorkBuddy })" in validate
            and "Accounts.Count(a => a.Enabled && a.Provider == buddy) > 1" in validate
        ),
        "poolRejectsDuplicateBuddyUserId": (
            "enabled.Where(a => a.BuddyUserId.Length > 0).GroupBy(a => a.BuddyUserId, StringComparer.Ordinal).Any(g => g.Count() > 1)" in validate
        ),
        "noLegacyVersionHeader": "X-DeepSeekDesktop-Version" not in product,
        "gatewayRedactsLogAndErrors": (
            'LogRedactor.Redact(line, this.settings, "")' in buddy_gw
            and 'UpstreamException => LogRedactor.Redact(ex.Message, settings, "")' in buddy_gw
        ),
        "poolOffTurnsOffRoundRobinAndDisablesExtras": (
            "candidate.BuddyRoundRobin = candidate.BuddyPool && BuddyRoundRobinBox.IsChecked == true;" in pool_opt
            and "foreach (string provider in new[] { Providers.CodeBuddy, Providers.WorkBuddy })" in pool_opt
            and "extra.Enabled = false;" in pool_opt
        ),
        "grokAndQingyanUseMaxRequestBytes": (
            "GatewayHost.BuildLoopbackServer(settings.Port, HandleAsync, GatewayImages.MaxRequestBytes)" in grok_gw
            and "GatewayHost.BuildLoopbackServer(settings.Port, HandleAsync, GatewayImages.MaxRequestBytes)" in qy_gw
        ),
    }


def fix_guards() -> dict:
    grok = read("src/EveProxy.Gateway/GrokGateway.cs")
    qy = read("src/EveProxy.Gateway/QingyanClient.cs")
    buddy_client = read("src/EveProxy.Gateway/BuddyClient.cs")
    buddy_gw = read("src/EveProxy.Gateway/BuddyGateway.cs")
    grok_handle = squash(member_body(grok, r"\bTask HandleAsync\(HttpContext context\)", "GrokGateway.HandleAsync"))
    grok_start = squash(member_body(grok, r"\bTask StartAsync\(", "GrokGateway.StartAsync"))
    qy_check = squash(member_body(qy, r"\bTask CheckAsync\(", "QingyanClient.CheckAsync"))
    buddy_open = squash(member_body(buddy_client, r"\bTask<HttpResponseMessage> OpenStreamAsync\(", "BuddyClient.OpenStreamAsync"))
    buddy_stream = squash(member_body(buddy_client, r"\bTask StreamIntoAsync\(", "BuddyClient.StreamIntoAsync"))
    buddy_events = squash(member_body(buddy_client, r"\bIAsyncEnumerable<JsonObject> EventsAsync\(", "BuddyClient.EventsAsync"))
    buddy_handle = squash(member_body(buddy_gw, r"\bTask HandleAsync\(HttpContext context\)", "BuddyGateway.HandleAsync"))
    buddy_take = squash(member_body(buddy_gw, r"\bSlot Take\(", "BuddyGateway.Take"))
    wait_idx = grok_handle.find("gate.WaitAsync(")
    post_gate = grok_handle[wait_idx:] if wait_idx >= 0 else ""
    unsaved_idx = qy_check.find("if (unsaved is var (pendingOld, pendingNext)) SaveRotated(pendingOld, pendingNext);")
    access_idx = qy_check.find("if (access.Length > 0")
    return {
        "grokRechecksInvalidAfterGate": wait_idx >= 0 and "if (Volatile.Read(ref state) == 3)" in post_gate,
        "grokStartDisposesOnFailure": "catch { await DisposeAsync(); throw; }" in grok_start,
        "qingyanRetriesUnsavedRotation": unsaved_idx >= 0 and access_idx >= 0 and unsaved_idx < access_idx,
        "buddyEnvelopeUsesErrorDetail": (
            "var detail = BuddyErrorDetail.Parse(envelope.RootElement);" in buddy_open
            and "if (detail.Code != 0) throw BuddyHttp.Failure(" in buddy_open
            and "await OpenStreamAsync(" in buddy_stream
            and "await OpenStreamAsync(" in buddy_events
        ),
        "buddyPoolTracksTriedSlots": (
            "HashSet<Slot>? tried = null;" in buddy_handle
            and "(tried ??= []).Add(slot);" in buddy_handle
            and "tried.Contains(slot)" in buddy_take
        ),
    }


# --------------------------------------------------------------------------- Lean output

def lean_string(value: str) -> str:
    return '"' + value.replace("\\", "\\\\").replace('"', '\\"').replace("\n", "\\n") + '"'


def lean_char(value: str) -> str:
    return "'" + {"\\": "\\\\", "'": "\\'", '"': '"'}.get(value, value) + "'"


def lean_list(items, render=lean_string, indent="") -> str:
    return "[" + ", ".join(render(i) for i in items) + "]"


def lean_bool(value: bool) -> str:
    return "true" if value else "false"


def generate() -> str:
    comps = projects()
    lines = [
        "-- Generated by verification/extract_architecture.py from the .csproj files and C# sources.",
        "-- Do not edit: run `python verification/extract_architecture.py` after changing the code.",
        "import EveProxy.Architecture.Model",
        "import EveProxy.Security.Model",
        "import EveProxy.Update.Guards",
        "import EveProxy.Update.Zip",
        "import EveProxy.Domain.Invariants",
        "",
        "namespace EveProxy.Extracted",
        "open EveProxy.Architecture EveProxy.Security EveProxy.Update EveProxy.Domain",
        "",
        "def architecture : Architecture := [",
    ]
    for i, c in enumerate(comps):
        version = "none" if c["version"] is None else f"some {lean_string(c['version'])}"
        lines += [
            f"  {{ name := {lean_string(c['name'])}, role := .{c['role']},",
            f"    windowsOnly := {lean_bool(c['windowsOnly'])}, usesUi := {lean_bool(c['usesUi'])}, hostsHttp := {lean_bool(c['hostsHttp'])},",
            f"    packages := {lean_list(c['packages'])},",
            f"    references := {lean_list(c['references'])},",
            f"    linkedSources := {lean_list(c['linkedSources'])},",
            f"    version := {version} }}" + ("," if i < len(comps) - 1 else ""),
        ]
    lines.append("]")
    lines += ["", "def deployments : List Deployment := ["]
    published = deployments()
    for i, d in enumerate(published):
        lines.append(f"  {{ project := {lean_string(d['project'])}, selfContained := {lean_bool(d['selfContained'])}, "
                     f"singleFile := {lean_bool(d['singleFile'])},")
        lines.append(f"    search := {lean_list(d['search'], lambda v: '.' + v)}, relative := {lean_list(d['relative'])} }}"
                     + ("," if i < len(published) - 1 else ""))
    lines.append("]")
    lines += ["", "def listeners : List ListenerSite := ["]
    sites = listeners()
    for i, s in enumerate(sites):
        address = ".loopback" if s["address"] == "loopback" else f".other {lean_string(s['address'])}"
        lines.append(f"  {{ file := {lean_string(s['file'])}, api := {lean_string(s['api'])}, address := {address} }}" + ("," if i < len(sites) - 1 else ""))
    lines.append("]")
    order = admission()
    lines += ["", "def admission : List (Check × Nat) := " + lean_list(order, lambda p: f"(.{p[0]}, {p[1]})")]
    lines += ["", "def gatewayHandlers : List GatewayHandler := ["]
    handlers = gateway_handlers()
    for i, h in enumerate(handlers):
        lines.append(f"  {{ gateway := {lean_string(h['gateway'])}, guardedFirst := {lean_bool(h['guardedFirst'])}, "
                     f"checksLocalKey := {lean_bool(h['checksLocalKey'])}, checksReady := {lean_bool(h['checksReady'])} }}" + ("," if i < len(handlers) - 1 else ""))
    lines.append("]")
    lines += ["", "def engineRequests : List EngineRequest := ["]
    requests = engine_requests()
    for i, r in enumerate(requests):
        lines.append(f"  {{ paths := {lean_list(r['paths'])}, credential := .{r['credential']} }}" + ("," if i < len(requests) - 1 else ""))
    lines.append("]")
    e = engine_config()
    lines += ["", "def engineConfig : EngineConfigFacts where",
              f"  corsOrigins := {lean_list(e['corsOrigins'])}",
              f"  adminPasswordHash := {lean_string(e['adminPasswordHash'])}",
              f"  adminSecretBytes := {e['adminSecretBytes']}",
              f"  apiKeyBytes := {e['apiKeyBytes']}",
              f"  gatewayAdminRoutes := {lean_list(e['gatewayAdminRoutes'])}",
              f"  adminFlagSelectsJwt := {lean_bool(e['adminFlagSelectsJwt'])}"]
    g = update_guards()
    lines += ["", "def updateGuards : UpdateGuards where"]
    for key, value in g.items():
        lines.append(f"  {key} := {lean_string(value) if isinstance(value, str) else lean_bool(value)}")
    z = zip_rules()
    lines += ["", "def zipRules : Zip.ZipRules where",
              f"  forbidden := {lean_list(z['forbidden'], lean_char)}",
              f"  controlBelow := {z['controlBelow']}",
              f"  reserved := {lean_list(z['reserved'])}",
              f"  rejectsEmpty := {lean_bool(z['rejectsEmpty'])}",
              f"  rejectsDotNames := {lean_bool(z['rejectsDotNames'])}",
              f"  rejectsTrailingDot := {lean_bool(z['rejectsTrailingDot'])}",
              f"  rejectsTrailingSpace := {lean_bool(z['rejectsTrailingSpace'])}",
              f"  normalizesBackslash := {lean_bool(z['normalizesBackslash'])}"]
    ch = channel_facts()
    lines += ["", "def channelFacts : ChannelFacts where",
              f"  switchOnlySetsProvider := {lean_bool(ch['switchOnlySetsProvider'])}",
              f"  switchClearsStartFailure := {lean_bool(ch['switchClearsStartFailure'])}",
              f"  engineRendersOnlyDeepSeek := {lean_bool(ch['engineRendersOnlyDeepSeek'])}",
              f"  defaultOrder := {lean_list(ch['defaultOrder'])}"]
    gs = gateway_security_facts()
    lines += ["", "def gatewaySecurity : GatewaySecurityFacts where"]
    for key, value in gs.items():
        lines.append(f"  {key} := {lean_bool(value)}")
    iso = isolation_facts()
    lines += ["", "def isolationFacts : IsolationFacts where",
              f"  codeBuddyLoginHosts := {lean_list(iso['codeBuddyLoginHosts'])}",
              f"  workBuddyLoginHosts := {lean_list(iso['workBuddyLoginHosts'])}",
              f"  workBuddyExtraDomains := {lean_list(iso['workBuddyExtraDomains'])}",
              f"  redactedFields := {lean_list(iso['redactedFields'])}",
              f"  redactorSortsLongestFirst := {lean_bool(iso['redactorSortsLongestFirst'])}",
              f"  redactorHidesUnknownAuthLines := {lean_bool(iso['redactorHidesUnknownAuthLines'])}"]
    ul = update_lookup_facts()
    lines += ["", "def updateLookup : UpdateLookupFacts where"]
    for key, value in ul.items():
        lines.append(f"  {key} := {lean_bool(value)}")
    bp = buddy_pool_facts()
    lines += ["", "def buddyPool : BuddyPoolFacts where"]
    for key, value in bp.items():
        lines.append(f"  {key} := {lean_bool(value)}")
    fg = fix_guards()
    lines += ["", "def fixGuards : FixGuards where"]
    for key, value in fg.items():
        lines.append(f"  {key} := {lean_bool(value)}")
    lines += ["", "end EveProxy.Extracted", ""]
    return "\n".join(lines)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--check", action="store_true", help="fail if the committed facts differ from the code")
    args = parser.parse_args()
    try:
        content = generate()
    except ExtractionError as error:
        print(f"FAIL: architecture extraction: {error}", file=sys.stderr)
        return 1
    current = OUTPUT.read_text(encoding="utf-8") if OUTPUT.exists() else ""
    if args.check:
        if current != content:
            print("FAIL: verification/lean/EveProxy/Extracted.lean is stale; run python verification/extract_architecture.py", file=sys.stderr)
            return 1
        print("PASS: extracted architecture facts match the code")
        return 0
    if current != content:
        OUTPUT.write_text(content, encoding="utf-8", newline="\n")
        print(f"Updated {OUTPUT.relative_to(ROOT).as_posix()}")
    else:
        print("Extracted architecture facts are up to date")
    return 0


if __name__ == "__main__":
    sys.exit(main())
