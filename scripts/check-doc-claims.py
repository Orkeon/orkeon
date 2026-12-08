#!/usr/bin/env python3
"""Check the numeric claims in the documentation against the code (DOC-02, lot F).

Ground truth is computed from the repository itself; the claims checked are the
ones that have historically rotted (provider/tool/example/project counts), and the
absence of any Orkeon version string from the pages a reader meets. A mismatch fails the build with an actionable message.

`--surface` prints the ground truth itself -- every number the front page shows, next
to the rule that produced it -- and exits; `--surface --json` prints it as JSON. That is
what `scripts/count-surface.sh` wraps: the numbers on the README are these, recomputed,
never typed.

It also carries two release-safety gates that need no build, so CI can run them on
every pull request through this one step (LOT K): the NuGet lineup must read the same
in its six hand-maintained copies, and scripts/check-package-closure.py's source-mode
checks must pass -- otherwise a closure regression is only discovered by publish.yml,
on a tag that is already cut.

Run from the repository root: python3 scripts/check-doc-claims.py
"""

from __future__ import annotations

import importlib.util
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ERRORS: list[str] = []

# Directory names never listed, anywhere: build output, dependency trees, the vendored
# packages cache. Most are ignored already; this keeps anything committed under one out.
PRUNED_DIRS = {"bin", "obj", "obj-linux", "node_modules", "packages", ".git", "artifacts",
               "_site", "TestResults"}


def git_files(root: Path, suffixes: tuple[str, ...]) -> list[Path]:
    """Every file under `root` whose name ends with one of `suffixes` that git would publish:
    tracked, or new and not ignored (`git ls-files --cached --others --exclude-standard`).

    Never a path .gitignore excludes: a working clone holds ignored trees a CI clone does
    not -- the third-party checkouts under examples/others/ are ~34,000 files, and walking
    them cost this gate more than ten minutes and some 361,000 false reports, locally only.
    Never the content of a private repository cloned inside the tree (`backstage/`,
    `experiments/`, excluded locally): a path cited here must resolve in this repository. Tracked files deleted from the work tree
    are skipped, and PRUNED_DIRS still apply to anything committed under such a name.
    A directory path, not a `**` pathspec: `git ls-files -- docs` lists docs/INDEX.md,
    where `'docs/**/*.md'` would silently skip it.
    """
    prefix = "" if root == ROOT else root.relative_to(ROOT).as_posix() + "/"
    out: list[Path] = []
    for rel in _git_listing():
        if not rel.startswith(prefix) or not rel.endswith(suffixes):
            continue
        if PRUNED_DIRS.intersection(rel.split("/")[:-1]) or not _exists(rel):
            continue
        out.append(ROOT / rel)
    return sorted(out)


_EXISTS: dict[tuple[Path, str], bool] = {}


def _exists(rel: str) -> bool:
    """Whether a listed path is a file on disk, asked once per path: a stat costs ~2 ms on
    the WSL mount this repository often lives on, and several listings share their files."""
    key = (ROOT, rel)
    if key not in _EXISTS:
        _EXISTS[key] = (ROOT / rel).is_file()
    return _EXISTS[key]


_GIT_LISTING: dict[Path, list[str]] = {}


def _git_listing() -> list[str]:
    """The repository's file list, read once per ROOT (tests point ROOT at a scratch repo)."""
    if ROOT not in _GIT_LISTING:
        result = subprocess.run(
            ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
            cwd=ROOT, capture_output=True, check=False)
        if result.returncode != 0:
            raise SystemExit("check-doc-claims: `git ls-files` failed -- run it from a git "
                             f"checkout: {result.stderr.decode(errors='replace').strip()}")
        _GIT_LISTING[ROOT] = sorted({r for r in result.stdout.decode("utf-8").split("\0") if r})
    return _GIT_LISTING[ROOT]


def fail(msg: str) -> None:
    ERRORS.append(msg)


def read(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8")


# --- ground truth -----------------------------------------------------------------------

def gt_version() -> str:
    props = read("src/Directory.Build.props")
    prefix = re.search(r"<VersionPrefix>([^<]+)</VersionPrefix>", props).group(1)
    suffix_m = re.search(r"<VersionSuffix>([^<]+)</VersionSuffix>", props)
    return f"{prefix}-{suffix_m.group(1)}" if suffix_m else prefix


def gt_llm_providers() -> int:
    llms = ROOT / "src/core/Orkeon.Infrastructure/LLMs"
    count = 0
    for f in llms.glob("*.cs"):
        if re.search(r":\s*(OpenAICompatibleProviderBase|HttpLlmProviderBase)\b",
                     f.read_text(encoding="utf-8")):
            count += 1
    return count


def tool_files() -> list[Path]:
    """One `*Tool.cs` file under src/ = one built-in tool class. This is THE counting rule
    for the tool number on the front page (the grep-by-base-class alternative undercounts:
    the relational database tools, the file-search tools and the code interpreter derive
    from intermediate bases and it misses all seven of them).
    Skipped: interfaces, doubles, adapters and decorators that match the glob without
    being built-in tools (ObservedTool is BUS-03's instrumentation decorator; AIAgentTool
    wraps a Microsoft Agent Framework agent the user supplies -- an interop adapter, not a
    catalogue entry; the scope freeze admits a new built-in tool only as a motivated
    exception of the owner, such as the e-mail family)."""
    skip = {"IBaseTool.cs", "MockTool.cs", "JsTool.cs", "ObservedTool.cs", "AIAgentTool.cs"}
    return [f for f in git_files(ROOT / "src", ("Tool.cs",)) if f.name not in skip]


def gt_tool_classes() -> int:
    return len(tool_files())


def gt_tool_names() -> set[str]:
    """The agent-visible name of every built-in tool: the positional UniqueName of the
    [ToolContract("…")] attribute when the file carries one, else the literal of a
    `Name => "…"` property (the two mechanisms ToolBase resolves, in that order)."""
    names: set[str] = set()
    for f in tool_files():
        text = f.read_text(encoding="utf-8")
        m = re.search(r'\[ToolContract\(\s*"([^"]+)"', text) or \
            re.search(r'string Name\s*=>\s*"([^"]+)"', text)
        if m:
            names.add(m.group(1))
        else:
            fail(f"{f.relative_to(ROOT)}: cannot extract the tool name "
                 f'(no [ToolContract("…")] and no Name => "…")')
    return names


def gt_examples() -> int:
    """A numbered example is a directory `examples/NN-<category>/NNN-<name>/` (two or
    three digits) holding a
    `config.yaml` or a `main.ork.ts`. Counted on disk -- examples/INDEX.md used to be the
    source, which made the README's "105" a claim about a document, not about the tree."""
    count = 0
    for category in sorted((ROOT / "examples").iterdir()):
        if not category.is_dir() or not re.match(r"^\d{2}-", category.name):
            continue
        for example in sorted(category.iterdir()):
            if example.is_dir() and re.match(r"^\d{2,3}-", example.name) and (
                    (example / "config.yaml").is_file() or (example / "main.ork.ts").is_file()):
                count += 1
    return count


def gt_src_projects() -> int:
    return len(git_files(ROOT / "src", (".csproj",)))


def gt_test_projects() -> int:
    return len(git_files(ROOT / "tests", (".csproj",)))


def gt_memory_stores() -> int:
    """Concrete memory stores: classes deriving MemoryProviderBase under Infrastructure/Memory.
    Decorators (encryption) wrap a store and are not one."""
    count = 0
    for f in git_files(ROOT / "src/core/Orkeon.Infrastructure/Memory", (".cs",)):
        if re.search(r"class \w+\s*:\s*MemoryProviderBase\b", f.read_text(encoding="utf-8")):
            count += 1
    return count


def gt_vfs_rules() -> int:
    """Distinct ORKVFS diagnostic ids declared by the analyzer."""
    ids: set[str] = set()
    for f in git_files(ROOT / "src/analyzers", (".cs",)):
        ids.update(re.findall(r'id:\s*"(ORKVFS\d+)"', f.read_text(encoding="utf-8")))
    return len(ids)


def gt_test_methods() -> tuple[int, int]:
    """`[Fact]` and `[Theory]` attributes at the start of a line, over tests/**/*.cs."""
    facts = theories = 0
    for f in git_files(ROOT / "tests", (".cs",)):
        text = f.read_text(encoding="utf-8")
        facts += len(re.findall(r"^\s*\[Fact\b", text, flags=re.M))
        theories += len(re.findall(r"^\s*\[Theory\b", text, flags=re.M))
    return facts, theories


def git_tags() -> list[str]:
    """`v*` tags, newest first; empty when the clone carries none (a shallow checkout).
    `versionsort.suffix=-` makes a pre-release older than its final version: without it git
    orders `v1.0.0-rc.7` after `v1.0.0`."""
    import subprocess
    try:
        out = subprocess.run(["git", "-c", "versionsort.suffix=-",
                              "tag", "--list", "v*", "--sort=-v:refname"],
                             cwd=ROOT, capture_output=True, text=True, check=True).stdout
    except (OSError, subprocess.CalledProcessError):
        return []
    return [line.strip() for line in out.splitlines() if line.strip()]


def gt_constants_satellites() -> int:
    """Orkeon.Constants.* satellites: one csproj per folder of src/constants."""
    return len(git_files(ROOT / "src/constants", (".csproj",)))


def gt_umbrella_satellites() -> int:
    """Orkeon.Constants.* satellites the `Orkeon` umbrella package embeds (its ProjectReferences)."""
    return len(re.findall(r'<ProjectReference Include="[^"]*Orkeon\.Constants\.[\w.]+\.csproj"',
                          read("src/packaging/Orkeon/Orkeon.csproj")))


def gt_tool_families() -> int:
    """Tool families of the `Orkeon.Tools` package: its ProjectReferences to Orkeon.Tools.<family>."""
    return len(re.findall(r'<ProjectReference Include="[^"]*Orkeon\.Tools\.[\w.]+\.csproj"[^>]*PrivateAssets',
                          read("src/packaging/Orkeon.Tools/Orkeon.Tools.csproj")))


def gt_opt_in_wrappers() -> int:
    """Opt-in wrapper packages beside `Orkeon`, `Orkeon.Tools` and `Orkeon.Templates`: *.Package.csproj under src/packaging."""
    return sum(1 for p in git_files(ROOT / "src/packaging", (".csproj",)) if p.name.endswith(".Package.csproj"))


def surface() -> list[tuple[str, object, str]]:
    """Every number the front page shows, with the rule that produced it."""
    facts, theories = gt_test_methods()
    tags = git_tags()
    return [
        ("version", gt_version(), "VersionPrefix[-VersionSuffix] in src/Directory.Build.props"),
        ("latest_tag", tags[0] if tags else None, "newest v* tag of the clone (None: no tags fetched)"),
        ("llm_providers", gt_llm_providers(),
         "*.cs in src/core/Orkeon.Infrastructure/LLMs deriving OpenAICompatibleProviderBase or HttpLlmProviderBase"),
        ("tool_classes", gt_tool_classes(),
         "*Tool.cs under src/ minus IBaseTool/MockTool/JsTool/ObservedTool/AIAgentTool (bin/obj pruned)"),
        ("memory_stores", gt_memory_stores(),
         "classes deriving MemoryProviderBase under src/core/Orkeon.Infrastructure/Memory"),
        ("examples", gt_examples(),
         "examples/NN-*/N{2,3}-*/ directories holding config.yaml or main.ork.ts"),
        ("vfs_rules", gt_vfs_rules(), 'distinct id: "ORKVFS…" under src/analyzers'),
        ("src_projects", gt_src_projects(), "*.csproj under src/"),
        ("test_projects", gt_test_projects(), "*.csproj under tests/"),
        ("constants_satellites", gt_constants_satellites(), "*.csproj under src/constants"),
        ("umbrella_satellites", gt_umbrella_satellites(),
         "Orkeon.Constants.* ProjectReferences of src/packaging/Orkeon/Orkeon.csproj"),
        ("tool_families", gt_tool_families(),
         "Orkeon.Tools.<family> ProjectReferences of src/packaging/Orkeon.Tools/Orkeon.Tools.csproj"),
        ("opt_in_wrappers", gt_opt_in_wrappers(), "*.Package.csproj under src/packaging"),
        ("test_facts", facts, "lines starting with [Fact under tests/**/*.cs"),
        ("test_theories", theories, "lines starting with [Theory under tests/**/*.cs"),
    ]


def print_surface(as_json: bool) -> None:
    rows = surface()
    if as_json:
        import json
        print(json.dumps({k: {"value": v, "rule": r} for k, v, r in rows}, indent=2))
        return
    width = max(len(k) for k, _, _ in rows)
    for key, value, rule in rows:
        print(f"{key:<{width}}  {str(value):>12}  {rule}")


# --- claim checks -----------------------------------------------------------------------

def expect_contains(path: str, needle: str, why: str) -> None:
    if needle not in read(path):
        fail(f"{path}: expected to state {needle!r} ({why})")


def expect_absent(path: str, pattern: str, why: str) -> None:
    hits = [
        f"{path}:{i + 1}" for i, line in enumerate(read(path).splitlines())
        if re.search(pattern, line)
    ]
    for hit in hits:
        fail(f"{hit}: stale pattern /{pattern}/ ({why})")


# --- no Orkeon version in the documentation ---------------------------------------------

# A release candidate in any form, and a final version the product's name introduces, in any case,
# after a package id or `--version`, or across markdown or `@` ("Orkeon 1.2.0", "orkeon v1.2.0",
# "Orkeon.Hosting 1.2.0", "Orkeon --version 1.2.0", "Orkeon **1.2.0**", "Orkeon@1.2.0"): a bare final
# version stays allowed, the pages cite third-party and example ones. A pre-1.0 beta line ("0.9.x-beta", "0.9.x (beta)")
# is one too: the product never ships it again.
VERSION_MENTION = re.compile(r"\b\d+\.\d+\.\d+[-~.]rc\b|\brc\.(?:\d+|\*|N)\b"
                             r"|(?i:\borkeon(?:\.[a-z]\w*)*(?:\s+--version)?[\s*@]+v?\d+\.\d+\.\d+\b)"
                             r"|\b0\.\d+\.x[- ]\(?beta\b")


def documentation_pages() -> list[Path]:
    """The pages a reader meets: the root guides, docs/ (both languages, ADRs included) and
    every README under src/, examples/ and installers/, and the llmproviders-test/ campaign
    reports. CHANGELOG.md is the one page whose
    subject is the versions, and stays out."""
    pages = [ROOT / name for name in ("README.md", "README.fr.md", "CLAUDE.md",
                                      "CONTRIBUTING.md", "CONTRIBUTING.fr.md")]
    pages += git_files(ROOT / "docs", (".md",))
    for folder in ("src", "examples", "installers"):
        pages += [f for f in git_files(ROOT / folder, (".md",)) if f.name.startswith("README")]
    # The provider campaigns: their reports and index name the commit, not a version.
    pages += git_files(ROOT / "llmproviders-test", (".md",))
    return pages


def check_no_version_mentions(version: str) -> None:
    exact = re.escape(version) if "-" in version else None
    for page in documentation_pages():
        rel = page.relative_to(ROOT).as_posix()
        for i, line in enumerate(page.read_text(encoding="utf-8").splitlines()):
            if VERSION_MENTION.search(line) or (exact and re.search(exact, line)):
                fail(f"{rel}:{i + 1}: names an Orkeon version -- the documentation states none "
                     f"(src/Directory.Build.props holds it; write `<version>`)")


# --- the tagged version, when the clone carries tags ------------------------------------

def check_tag_matches_version(version: str) -> None:
    """When a tag `v<version>` exists, the props version is the released one and nothing
    may claim otherwise; when the newest `v*` tag is *ahead* of the props version, the
    version bump was forgotten after a release. A clone without tags (shallow checkout)
    proves nothing either way and is skipped silently."""
    tags = git_tags()
    if not tags:
        return
    newest = tags[0]
    if newest != f"v{version}" and f"v{version}" in tags:
        fail(f"src/Directory.Build.props: version {version} is tagged but {newest} is newer "
             f"-- bump the version after a release")


# --- NuGet lineup: six hand-written copies, one truth ------------------------------------

def load_closure_module():
    """scripts/check-package-closure.py is not an importable module name (hyphens), and
    it is the file that owns the lineup constant and the source-mode checks."""
    spec = importlib.util.spec_from_file_location(
        "check_package_closure", ROOT / "scripts/check-package-closure.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def lineup_from_publish_gate() -> list[str]:
    """The --lineup arguments of publish.yml's closure-gate step."""
    m = re.search(r"check-package-closure\.py[^\n]*--lineup ([^\n]+)",
                  read(".github/workflows/publish.yml"))
    if not m:
        fail(".github/workflows/publish.yml: no `--lineup ...` closure-gate arguments found")
        return []
    return m.group(1).split()


def lineup_from_publish_push() -> list[str]:
    """The ids of publish.yml's NuGet.org push loop."""
    m = re.search(r"for id in ([^;]+); do", read(".github/workflows/publish.yml"))
    if not m:
        fail(".github/workflows/publish.yml: no `for id in ...; do` NuGet.org push loop found")
        return []
    return m.group(1).split()


def lineup_from_matrix(path: str) -> list[str]:
    """The PackageIds of the publication matrix' lineup table, in table order. One cell
    may name several ids (the ONNX reranker pair ships as one row)."""
    text = read(path)
    m = re.search(r"^## [^\n]*lineup[^\n]*$", text, flags=re.M | re.I)
    if not m:
        fail(f"{path}: no '## ... lineup ...' section heading found")
        return []
    section_text = re.split(r"^## ", text[m.end():], maxsplit=1, flags=re.M)[0]
    ids: list[str] = []
    for row in re.findall(r"^\|([^|]+)\|", section_text, flags=re.M):
        for pkg_id in re.findall(r"`(Orkeon[A-Za-z0-9.]*)`", row):
            if pkg_id not in ids:
                ids.append(pkg_id)
    return ids


def lineup_from_contributing(path: str) -> list[str]:
    """The PackageIds spelled out in CONTRIBUTING's release process, in push order.
    This copy is prose rather than a table or a shell loop, which is exactly why it was
    the one nobody compared: a maintainer following the release steps reads it, and it
    is the only copy that also states the push order in words."""
    text = read(path)
    heading = r"^## Release Process$" if not path.endswith(".fr.md") else r"^## Processus de release$"
    m = re.search(heading, text, flags=re.M)
    if not m:
        fail(f"{path}: no release-process section heading found")
        return []
    section = re.split(r"^## ", text[m.end():], maxsplit=1, flags=re.M)[0]
    ids: list[str] = []
    for pkg_id in re.findall(r"`(Orkeon[A-Za-z0-9.]*)`", section):
        if pkg_id not in ids:
            ids.append(pkg_id)
    return ids


def check_lineup_copies(canonical: list[str]) -> None:
    """The six lineup ids are typed independently in six places and nothing compared
    them until now: publish.yml's closure-gate arguments, publish.yml's push loop, the
    publication matrix (EN + its FR mirror), CONTRIBUTING's release process (EN + FR),
    and check-package-closure.py's LINEUP.
    Any of them going stale is how a package silently stops being published -- or worse,
    keeps being published after the matrix says it was discontinued."""
    copies = {
        ".github/workflows/publish.yml (closure-gate --lineup)": lineup_from_publish_gate(),
        ".github/workflows/publish.yml (NuGet.org push loop)": lineup_from_publish_push(),
        "docs/reference/publication-matrix.md (lineup table)":
            lineup_from_matrix("docs/reference/publication-matrix.md"),
        "docs/fr/reference/publication-matrix.md (tableau du lineup)":
            lineup_from_matrix("docs/fr/reference/publication-matrix.md"),
        "CONTRIBUTING.md (release process)": lineup_from_contributing("CONTRIBUTING.md"),
        "CONTRIBUTING.fr.md (processus de release)":
            lineup_from_contributing("CONTRIBUTING.fr.md"),
    }
    for where, ids in copies.items():
        if not ids:
            continue  # already reported by the parser
        if set(ids) != set(canonical):
            fail(f"{where}: lineup {sorted(ids)} differs from "
                 f"scripts/check-package-closure.py LINEUP {sorted(canonical)}")

    # The push order is load-bearing, not cosmetic: `Orkeon` must go first because every
    # other lineup package depends on it and NuGet orders nothing (the rc.1/rc.2 shape).
    ordered = [
        ".github/workflows/publish.yml (NuGet.org push loop)",
        "CONTRIBUTING.md (release process)",
        "CONTRIBUTING.fr.md (processus de release)",
    ]
    for where in ordered:
        ids = copies[where]
        if ids and ids[0] != canonical[0]:
            fail(f"{where}: the lineup starts with {ids[0]!r}; {canonical[0]!r} must come "
                 f"first (its dependents would expose an unrestorable package otherwise)")


# --- private maintainer repositories must not leak into anything a public reader reads ----------------

# `experiments/` and `backstage/` are the maintainers' private repositories and `project/` is
# the maintainer's workspace above them: a public clone gets nothing at all. A pointer
# into them is not a broken link -- docfx renders code spans as literal text and stays
# green -- it is a dead end the reader only discovers by trying. The 2026-09-07 sweep found
# 24 such lines across 14 files, plus 46 in `src/**` XML doc comments that docfx
# republishes under `api/**.yml`; `project/` was found later, by the cited-path rule
# below, which is why that second check exists at all.
#
# Four patterns, because each catches what the others miss. Pattern 3 matches the
# DISCLAIMER, not the pointer: the state this gate exists to prevent was reached by adding
# a warning instead of removing the reference.
PRIVATE_LEAK_PATTERNS: list[tuple[str, str]] = [
    (r"(?<![\w/.-])(experiments|backstage|project)/", "path into private maintainer material"),
    (r"\bexp ?-?0\d\b", "private experiment codename (exp07, exp 02, ...)"),
    (
        r"private [`*_]*(experiments|backstage)[`*_]* submodule|sous-module priv\u00e9|submodule priv\u00e9",
        "disclaimer about a private submodule -- remove the pointer instead of warning about it",
    ),
    (r"`chapters?/\d|See chapter \d", "private design-archive chapter"),
]

# Legitimately mentions those repositories, and stays out of the scan:
#   CLAUDE.md                    -- maintainer-facing; docfx.json excludes it from the site
#   scripts/smoke-onboarding/*   -- maintainer tooling that operates on those paths
#   examples/others/README.md    -- its `backstage/` is github.com/backstage/backstage,
#                                   a third-party OSS corpus used as a benchmark
PRIVATE_LEAK_EXCLUDED = {"examples/others/README.md"}


# What each root contributes to the scan, by suffix.
PRIVATE_LEAK_ROOTS: list[tuple[str, tuple[str, ...]]] = [
    ("docs", (".md",)),
    ("examples", (".md",)),          # README.md and the example pages beside them
    ("src", (".cs", ".ts", ".js", ".csproj", ".props", ".targets")),
    ("tests", (".cs",)),
    ("installers", (".wxs",)),
    (".github", (".yml",)),
]


def private_leak_files() -> list[Path]:
    """Everything a public reader reads.

    Four groups, and the last three were added after a review found the first one alone
    left more uncovered than it covered:

      the site           -- docs/ in both languages, the root pages, the example READMEs;
      what docfx ships   -- `src/**/*.cs` XML comments, republished under `api/**.yml`;
      what the tool ships -- `src/**/*.js|*.ts`, the typings included: the `orkeon`
                            tool embeds the roll-up of `Typings/*.d.ts` and
                            `orkeon-cli.d.ts` and writes them on `orkeon typings`, and
                            `forge-assistant.ork.js` is an EmbeddedResource too, so
                            their headers reach every consumer who never clones the repo;
      what a clone reads -- `tests/**/*.cs` (22 live pointers when this was widened),
                            the build files, the installer and the Dockerfiles. A test
                            comment is not published, but it is the first thing a
                            contributor opens, and it must not cite what they cannot see.
    """
    out: list[Path] = []
    seen: set[Path] = set()

    def add(path: Path) -> None:
        if path in seen:
            return
        seen.add(path)
        if path.relative_to(ROOT).as_posix() in PRIVATE_LEAK_EXCLUDED:
            return
        out.append(path)

    # CHANGELOG.md IS scanned: docfx publishes it as CHANGELOG.html and indexes it for
    # search, so it is documentation by any definition a reader would use. It carried seven
    # private pointers when this was widened. Rewording one to drop an unfollowable path is
    # not rewriting history -- every measurement, date and gap id was kept.
    top_level = [rel for rel in _git_listing() if "/" not in rel and _exists(rel)]
    for rel in top_level:
        if (rel.endswith(".md") and rel != "CLAUDE.md") or rel.startswith("Dockerfile") \
                or rel == "Directory.Build.props":
            add(ROOT / rel)

    for root_name, suffixes in PRIVATE_LEAK_ROOTS:
        for path in git_files(ROOT / root_name, suffixes):
            add(path)

    return sorted(out)


# --- a cited path must be a path that exists -------------------------------------------

# The check above enumerates names, so it only ever catches the roots someone thought to
# list. `project/` -- the maintainer workspace above the two private repositories -- proves the
# failure mode: 11 citations (3 in `src/**`, all on public types whose XML doc docfx
# republishes and the `orkeon` package ships; 6 in `tests/**`; 2 in CHANGELOG.md) survived
# the whole sweep that invented the check above, because nobody had written "project" in a
# pattern.
#
# This one asks a question no blocklist has to be kept current for: a `.md` file cited with
# a directory component in code that ships must be findable in this repository. Restricted
# to `src/**` and `tests/**` -- the surface docfx republishes and NuGet packs -- because
# that is where the false-positive rate is zero. Prose keeps the name-based check: a README
# legitimately writes `docs/orchestration/new-type.md` for a file the reader will create.
#
# "Findable" means a repo-root path, a path relative to the citing file, OR a path SUFFIX of
# something tracked -- because a suffix is a legitimate way to cite: RagEvalCase documents
# `corpus/faq-returns.md` to illustrate the suffix matching its own field performs, and
# spelling the full path there would destroy the example. Suffix resolution costs nothing in
# strictness: no file in this tree ends with `project/prompts/...`.
CITED_MD = re.compile(r"(?:<c>|`)((?:[A-Za-z0-9_.-]+/)+[A-Za-z0-9_.-]+\.md)(?:</c>|`)")
CITED_PATH_ROOTS = ("src/", "tests/")
CITED_PATH_SUFFIXES = (".cs", ".ts", ".js")


def known_md_files() -> list[str]:
    """Every `.md` path in the tree, for suffix resolution.

    What git would publish (git_files): the private repositories' contents and ignored
    trees are not in it, so a citation resolves only against this repository.
    """
    return [p.relative_to(ROOT).as_posix() for p in git_files(ROOT, (".md",))]


def check_private_submodule_leaks() -> None:
    """Fail on any pointer to a private maintainer repository in public-facing material.

    Deliberately NOT covered, so this gate is not itself a false claim: git history and
    commit messages; the private repositories' own contents; `scripts/` tooling, which has
    to spell the names to match them; the files listed in PRIVATE_LEAK_EXCLUDED; and
    non-text assets. Lists through git_files(): directory paths, never a `**` pathspec,
    because `git grep -- 'docs/**/*.md'` silently skips `docs/INDEX.md` -- the globstar
    needs a directory level, and a gate must not have that failure mode.
    """
    compiled = [(re.compile(pat), why) for pat, why in PRIVATE_LEAK_PATTERNS]
    md_files = known_md_files()
    for path in private_leak_files():
        rel = path.relative_to(ROOT).as_posix()
        try:
            lines = path.read_text(encoding="utf-8").splitlines()
        except UnicodeDecodeError:
            continue
        # The cited-path rule rides along on the same read: a second walk over `src/**`
        # and `tests/**` doubled this gate's runtime for material already in hand.
        cites = rel.startswith(CITED_PATH_ROOTS) and rel.endswith(CITED_PATH_SUFFIXES)
        for i, line in enumerate(lines):
            for rx, why in compiled:
                if rx.search(line):
                    fail(f"{rel}:{i + 1}: points at private material ({why}): {line.strip()[:100]}")
            if not cites:
                continue
            for cited in CITED_MD.findall(line):
                if (ROOT / cited).exists() or (path.parent / cited).exists():
                    continue
                if any(t.endswith("/" + cited) for t in md_files):
                    continue
                fail(f"{rel}:{i + 1}: cites {cited!r}, which does not exist in this "
                     f"repository -- a reader cannot open it")


# --- counts written in prose and in trees, on every docs page --------------------------

NUMBER_WORDS = {w: i + 1 for i, w in enumerate((
    "one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen "
    "sixteen seventeen eighteen nineteen twenty").split())}
NUMBER_WORDS.update({w: i + 1 for i, w in enumerate((
    "un deux trois quatre cinq six sept huit neuf dix onze douze treize quatorze quinze seize "
    "dix-sept dix-huit dix-neuf vingt").split())})
NUM = r"(\d+|" + "|".join(sorted(NUMBER_WORDS, key=len, reverse=True)) + r")"

# Pages that are dated records keep the numbers of their day: ADRs (and the amendments they carry).
# The ADR index (docs/adr/README.md) states the current status and stays checked.
HISTORICAL_DOCS = ("docs/adr/ADR-", "docs/fr/adr/ADR-")
# Words between a number and "satellites" that end the claim: "one of the satellites" counts nothing.
CLAIM_BREAK = r"(?!(?:of|the|its|their|and|in|which|de|des|les|du|ses|leurs|et|dans|qui|" + NUM[1:-1] + r")\b)"


def number_of(token: str) -> int:
    return int(token) if token.isdigit() else NUMBER_WORDS[token.lower()]


def docs_pages() -> list[tuple[str, str]]:
    pages = []
    for f in git_files(ROOT / "docs", (".md",)):
        rel = f.relative_to(ROOT).as_posix()
        if not rel.startswith(HISTORICAL_DOCS):
            pages.append((rel, f.read_text(encoding="utf-8")))
    return pages


def expect_counts(pages: list[tuple[str, str]], pattern: str, allowed: set[int], why: str) -> None:
    """Every match of `pattern` (group 1 = the number, digits or word) must be in `allowed`."""
    for rel, text in pages:
        for m in re.finditer(pattern, text, flags=re.I):
            claimed = number_of(m.group(1))
            if claimed not in allowed:
                line = text.count("\n", 0, m.start()) + 1
                want = "/".join(str(a) for a in sorted(allowed))
                fail(f"{rel}:{line}: states {m.group(1)!r} ({why}: the code says {want})")


def check_docs_counts(tools: int, src_projects: int, test_projects: int) -> None:
    pages = docs_pages()
    expect_counts(pages, rf"\b{NUM}\*{{0,2}}\s+(?:built-in\s+(?:tools\b|tool\s+classes)|outils\s+int[ée]gr[ée]s)",
                  {tools}, "built-in tool classes")
    expect_counts(pages, rf"\b{NUM}\*{{0,2}}\s+(?:tools\s+by\s+category|outils\s+par\s+cat[ée]gorie)",
                  {tools}, "built-in tool classes")
    expect_counts(pages, rf"\bsrc/\s+#\s*{NUM}\s+(?:projects|projets)", {src_projects},
                  "csproj count under src/")
    expect_counts(pages, rf"\btests/\s+#\s*{NUM}\s+(?:projects|projets)", {test_projects},
                  "csproj count under tests/")
    # A satellite count is either the folder src/constants or what the umbrella package embeds.
    expect_counts(pages, rf"\b{NUM}\s+(?:{CLAIM_BREAK}[\w-]+\s+){{0,3}}?(?:`Orkeon\.Constants\.\*`\s+)?satellites\b",
                  {gt_constants_satellites(), gt_umbrella_satellites()}, "Orkeon.Constants.* satellites")
    families = {gt_tool_families()}
    expect_counts(pages, rf"\b{NUM}\s+(?:built-in\s+)?tool\s+families", families,
                  "Orkeon.Tools families")
    expect_counts(pages, rf"\b{NUM}\s+familles\s+d['\u2019]outils", families, "Orkeon.Tools families")
    expect_counts(pages, rf"\b{NUM}\s+(?:projects|projets)?\s*`Orkeon\.Tools\.<(?:family|famille)>`",
                  families, "Orkeon.Tools families")
    wrappers = {gt_opt_in_wrappers()}
    expect_counts(pages, rf"\b{NUM}\s+(?:opt-in\s+wrappers|enveloppes\s+optionnelles)", wrappers,
                  "opt-in wrapper packages")


def main(argv: list[str]) -> int:
    if "--surface" in argv:
        print_surface(as_json="--json" in argv)
        return 0

    version = gt_version()
    providers = gt_llm_providers()
    tools = gt_tool_classes()
    examples = gt_examples()
    src_projects = gt_src_projects()
    test_projects = gt_test_projects()
    stores = gt_memory_stores()

    print(f"ground truth: version={version} providers={providers} tool-classes={tools} "
          f"memory-stores={stores} examples={examples} src-projects={src_projects} "
          f"test-projects={test_projects}")

    # Version — src/Directory.Build.props is its only home. The documentation names no
    # Orkeon pre-release (`1.0.0-rc.6`, `rc.3`, `rc.*`): such a mention is stale at the
    # next tag. Placeholders (`<version>`, `<X.Y.Z>-<pre>`) say what a reader needs.
    check_no_version_mentions(version)

    # LLM provider count.
    expect_contains("README.md", f"{providers} LLM provider",
                    f"{providers} concrete providers in src/core/Orkeon.Infrastructure/LLMs")
    expect_contains("CLAUDE.md", f"{providers} LLM provider", "provider count")
    expect_contains("docs/INDEX.md", f"{providers} providers", "provider count")
    expect_contains("docs/fr/INDEX.md", f"{providers} providers", "provider count")
    expect_contains("README.fr.md", f"{providers} fournisseurs LLM", "provider count")

    # Tool-name parity: docs/tools/inventory.md is the reference catalogue — every
    # built-in tool must be named there (both languages), every name its tables list
    # must exist in the code, and its summary total must match. This is the gate that
    # keeps "shipped but undocumented" (xlsx_reader) and "documented but nonexistent"
    # (bing_search) from ever coming back.
    tool_names = gt_tool_names()
    for path in ("docs/tools/inventory.md", "docs/fr/tools/inventory.md"):
        text = read(path)
        for name in sorted(tool_names):
            if f"`{name}`" not in text:
                fail(f"{path}: built-in tool `{name}` is not documented")
        documented = set(re.findall(r"^\| `([a-z][a-z0-9_]*)` \|", text, flags=re.M))
        for name in sorted(documented - tool_names):
            fail(f"{path}: documents `{name}`, which matches no built-in tool class")
        if f"**{tools}**" not in text:
            fail(f"{path}: the per-package summary total must state {tools}")

    # Tool-class count, exact everywhere. The READMEs used to carry a "N+" floor, which
    # is a number nobody can check: "75+" read as approximate while CLAUDE.md said 79 and
    # a narrower grep said 73. One rule (tool_files), one number, every page.
    expect_contains("CLAUDE.md", f"{tools} built-in tool classes", "count of *Tool.cs under src/")
    for path, needle in (("README.md", f"{tools} built-in tools"),
                         ("README.fr.md", f"{tools} outils intégrés"),
                         ("docs/INDEX.md", f"{tools} tools by category"),
                         ("docs/fr/INDEX.md", f"{tools} outils par catégorie")):
        expect_contains(path, needle, "exact tool count -- no 'N+' floor")
        expect_absent(path, r"\b\d+\+ (?:built-in tools|tools by category|tools,|outils)",
                      "a 'N+' floor is not a verifiable number")

    # RaggableTree tool count: the *Tool.cs files of Orkeon.Tools.Analysis, computed.
    analysis = sum(1 for f in tool_files() if "src/tools/Orkeon.Tools.Analysis/" in f.as_posix())
    for path in ("docs/INDEX.md", "docs/fr/INDEX.md"):
        for i, line in enumerate(read(path).splitlines()):
            if "raggable-tree.md" in line:
                for m in re.finditer(r"\b(\d+) tools\b", line):
                    if int(m.group(1)) != analysis:
                        fail(f"{path}:{i + 1}: RaggableTree line states {m.group(1)} tools "
                             f"(*Tool.cs under src/tools/Orkeon.Tools.Analysis: {analysis})")

    # The same counts in every page of docs/ (ADRs are dated records and keep their day's numbers).
    check_docs_counts(tools, src_projects, test_projects)

    # Memory stores.
    expect_contains("README.md", f"{stores} memory providers", "classes deriving MemoryProviderBase")
    expect_contains("README.fr.md", f"{stores} fournisseurs de mémoire", "classes deriving MemoryProviderBase")

    # Examples count -- on disk, and examples/INDEX.md must agree with the disk.
    for path in ("README.md", "README.fr.md"):
        expect_contains(path, f"{examples} ", "numbered example directories under examples/")
    expect_contains("examples/INDEX.md", f"**{examples}** numbered crew examples",
                    "numbered example directories under examples/")

    # Project counts.
    expect_contains("CLAUDE.md", f"**{src_projects} src projects**", "csproj count under src/")
    expect_contains("CLAUDE.md", f"**{test_projects} test projects**", "csproj count under tests/")
    expect_contains("CONTRIBUTING.md", f"**{src_projects} src projects across", "csproj count under src/")
    expect_contains("CONTRIBUTING.fr.md", f"**{src_projects} projets src répartis", "csproj count under src/")

    # Known-stale patterns that must never come back (outside legitimate history).
    for path in ("README.md", "README.fr.md", "docs/INDEX.md", "docs/fr/INDEX.md"):
        expect_absent(path, r"\b12(th|e|ᵉ)? (LLM )?(provider|fournisseur)", "Gemini is the 13th provider")

    # Tag state is never asserted in prose: the README said "the latest tag is v1.0.0-rc.2"
    # for two days after v1.0.0-rc.3 was tagged and its packages were on NuGet.org. The
    # Release badge and `git tag` are live; a sentence is not.
    for path in ("README.md", "README.fr.md", "CLAUDE.md"):
        expect_absent(path, r"not yet tagged|latest tag is|dernier tag est|pas encore tagu",
                      "tag state must not be asserted in prose -- git tag is the authority")
    check_tag_matches_version(version)

    # Release-safety gates that need no build, so they run on every PR here rather than
    # only on the tag (LOT K): the six copies of the NuGet lineup, and the csproj-only
    # half of the package-closure gate that publish.yml otherwise runs after `dotnet pack`.
    check_private_submodule_leaks()

    closure = load_closure_module()
    check_lineup_copies(closure.LINEUP)
    for e in closure.source_errors(list(closure.LINEUP)):
        fail(f"check-package-closure (source mode): {e}")

    if ERRORS:
        print(f"\ncheck-doc-claims FAILED — {len(ERRORS)} problem(s):")
        for e in ERRORS:
            print(f"  ::error::{e}")
        return 1
    print("check-doc-claims passed: documentation counts match the code.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
