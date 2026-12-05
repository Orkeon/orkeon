#!/usr/bin/env python3
"""Package-closure gate (PUB-24 P0.2 / PUB-25).

Two guarantees, both learned the hard way (Orkeon.Application/Infrastructure
rc.1-rc.2 shipped to NuGet.org with five unrestorable Orkeon.* dependencies),
plus a source-only mode that proves as much of them as csproj files can, early:

1. RESTORABILITY — every `Orkeon.*` dependency declared by a nupkg of the
   public lineup must itself be part of the lineup. A violation means a
   consumer hits NU1101 on `dotnet restore`.

2. UMBRELLA DRIFT — the packaging projects (src/packaging/*) embed assemblies
   whose ProjectReferences carry PrivateAssets="all", so the externals of the
   embedded projects do NOT flow into the nuspec and are re-declared by hand.
   This check recomputes the union from the embedded csproj files and fails if
   the nuspec is missing any of it (a missing dependency breaks consumers at
   runtime with FileNotFoundException, not at restore). The union is taken over
   the whole ProjectReference closure, not the first level: an embedded assembly
   drags its own references along, and their externals are just as absent from
   the nuspec as its own.

3. SOURCE MODE (`--source-only`) — everything the csproj files alone can prove,
   with no pack and no build, so a closure regression is caught on the PR that
   introduces it instead of on the tag that ships it: the lineup ids all exist and
   are packable, no packable project has appeared outside the declared feeds, a
   lineup package would declare no out-of-lineup `Orkeon.*` nuspec dependency,
   every assembly the embedded ones reach transitively ships somewhere in the
   lineup, and the umbrella externals match their embedded projects. Only the
   "what actually landed in lib/" comparison needs a real nupkg and stays tag-only.

4. EXACT RANGES BETWEEN FRIENDS (#534) — a package whose assemblies use internals of
   an assembly shipped in another package (InternalsVisibleTo) depends on that package
   at the exact version, `[x]`, never at the minimum NuGet writes by default: a consumer
   pairing other versions would get TypeLoadException or MissingMethodException at run
   time. The source mode requires the ProjectReference to the granting package to carry
   OrkeonExactVersion="true" (src/Directory.Build.targets packs it as `[x]`); the
   artifacts mode reads the packed range. A friend that cannot be resolved is an error.

Usage:
    # on a tag, after `dotnet pack` (publish.yml) — the full check
    python3 scripts/check-package-closure.py --artifacts artifacts \
        --lineup Orkeon Orkeon.Tools Orkeon.Rag.Onnx Orkeon.Rag.Onnx.Model \
                 Orkeon.Tools.Embeddings.Local Orkeon.Scripting.Cli

    # on every pull request, no build needed — run through scripts/check-doc-claims.py
    python3 scripts/check-package-closure.py --source-only

`--lineup` defaults to LINEUP below. publish.yml still spells the list out, and
scripts/check-doc-claims.py fails the build if any of its six hand-written copies
(this constant, the two publish.yml lists, the publication matrix + its FR mirror)
ever drifts from the others.
"""

from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path
from typing import NamedTuple

REPO = Path(__file__).resolve().parent.parent
PACKAGING = {
    "Orkeon": REPO / "src/packaging/Orkeon/Orkeon.csproj",
    "Orkeon.Tools": REPO / "src/packaging/Orkeon.Tools/Orkeon.Tools.csproj",
    "Orkeon.Rag.Onnx": REPO / "src/packaging/Orkeon.Rag.Onnx/Orkeon.Rag.Onnx.Package.csproj",
    "Orkeon.Tools.Embeddings.Local": REPO / "src/packaging/Orkeon.Tools.Embeddings.Local/Orkeon.Tools.Embeddings.Local.Package.csproj",
    "Orkeon.Interop.AgentFramework": REPO / "src/packaging/Orkeon.Interop.AgentFramework/Orkeon.Interop.AgentFramework.Package.csproj",
    "Orkeon.Interop.AgentCli": REPO / "src/packaging/Orkeon.Interop.AgentCli/Orkeon.Interop.AgentCli.Package.csproj",
    "Orkeon.Hosting.Aspire": REPO / "src/packaging/Orkeon.Hosting.Aspire/Orkeon.Hosting.Aspire.Package.csproj",
    "Orkeon.Scripting": REPO / "src/packaging/Orkeon.Scripting/Orkeon.Scripting.Package.csproj",
    "Orkeon.Forge": REPO / "src/packaging/Orkeon.Forge/Orkeon.Forge.Package.csproj",
    "Orkeon.Cli.TerminalGui": REPO / "src/packaging/Orkeon.Cli.TerminalGui/Orkeon.Cli.TerminalGui.Package.csproj",
}
NON_FLOWING = {"Microsoft.CodeAnalysis.PublicApiAnalyzers"}  # PrivateAssets=all analyzers
# Externals that deliver what a consumer needs through their `build/` assets: NuGet's default
# for a reference (PrivateAssets="contentfiles;analyzers;build") writes exclude="Build,Analyzers"
# into the nuspec, and NuGet narrows the assets of a package to what every link of the path
# from the consumer lets through. A single link that hides `build` - the reference to the
# external itself, or the reference to an Orkeon package whose closure reaches it - and the
# consumer never runs that target, so every such link lets `build` flow (#368).
BUILD_ASSET_EXTERNALS = {
    # build/SmartComponents.LocalEmbeddings.targets downloads the BGE-micro-v2 model and
    # vocabulary on the consumer's first build and copies them to LocalEmbeddingsModel/default/;
    # without it AddOrkeonLocalEmbeddings() throws at startup.
    "SmartComponents.LocalEmbeddings",
}
# NuGet's PrivateAssets when a reference names none.
DEFAULT_PRIVATE_ASSETS = "contentfiles;analyzers;build"


class Reference(NamedTuple):
    """A PackageReference or ProjectReference item of a csproj, its metadata merged from the
    attributes and child elements of its Include and of the Update items that follow it."""
    kind: str  # "Package" or "Project"
    include: str
    metadata: dict[str, str]  # metadata name, lower-cased -> value


def reference_items(project: Path) -> list[Reference]:
    """The reference items of `project`, read as XML. Conditions are ignored."""
    root = ET.parse(project).getroot()
    items: dict[tuple[str, str], Reference] = {}
    for el in root.iter():
        tag = strip_ns(el.tag)
        if tag not in ("PackageReference", "ProjectReference"):
            continue
        kind = tag.removesuffix("Reference")
        metadata = {k.lower(): v for k, v in el.attrib.items() if k not in ("Include", "Update", "Remove")}
        for child in el:
            metadata[strip_ns(child.tag).lower()] = (child.text or "").strip()
        if "Include" in el.attrib:
            for name in filter(None, (n.strip() for n in el.attrib["Include"].split(";"))):
                items[(kind, name.lower())] = Reference(kind, name, dict(metadata))
        elif "Update" in el.attrib:
            for name in filter(None, (n.strip() for n in el.attrib["Update"].split(";"))):
                existing = items.get((kind, name.lower()))
                if existing is not None:  # an Update applies to the items defined before it
                    existing.metadata.update(metadata)
    return list(items.values())


def asset_tags(value: str | None) -> set[str]:
    return {t.strip().lower() for t in re.split(r"[;,]", value or "") if t.strip()}


def flows_build(include: set[str], excluded: set[str]) -> bool:
    return bool({"all", "build"} & include) and not {"all", "build"} & excluded


def reference_flows_build(ref: Reference) -> bool:
    """Whether `ref` lets the `build` assets of what it references reach a consumer: NuGet
    keeps IncludeAssets minus ExcludeAssets minus PrivateAssets, and an absent (or empty)
    PrivateAssets means DEFAULT_PRIVATE_ASSETS, which holds `build`."""
    private = asset_tags(ref.metadata.get("privateassets") or DEFAULT_PRIVATE_ASSETS)
    excluded = asset_tags(ref.metadata.get("excludeassets"))
    include = asset_tags(ref.metadata.get("includeassets") or "all")
    return flows_build(include, private | excluded)


def is_embedded(ref: Reference) -> bool:
    """A ProjectReference whose assembly the package embeds: no nuspec dependency."""
    return "all" in asset_tags(ref.metadata.get("privateassets"))


def nuspec_dependency_flows_build(el: ET.Element) -> bool:
    return flows_build(asset_tags(el.attrib.get("include") or "all"), asset_tags(el.attrib.get("exclude")))


_CLOSURE: dict[Path, frozenset[str]] = {}


def package_closure(project: Path) -> frozenset[str]:
    """The external packages a consumer restores through the package `project` publishes as:
    for a lineup wrapper (`project` is the wrapper or the project it wraps), the wrapper's own
    PackageReferences and the closures of its nuspec dependencies; for a project packed from
    its own csproj, the externals of its ProjectReference closure."""
    project = project.resolve()
    if project in _CLOSURE:
        return _CLOSURE[project]
    by_path = {csproj.resolve(): csproj for csproj in PACKAGING.values()}
    wrapper = by_path.get(project)
    if wrapper is None and project.is_file():
        wrapped_id = wrapped_lineup_id(project)
        wrapper = PACKAGING[wrapped_id] if wrapped_id else None
    _CLOSURE[project] = frozenset()  # a cycle contributes nothing more
    if wrapper is None:
        found = external_union([project]) if project.is_file() else set()
    else:
        found = set()
        for ref in reference_items(wrapper):
            if ref.kind == "Package":
                found.add(ref.include)
            elif not is_embedded(ref) and ref.metadata.get("referenceoutputassembly", "").lower() != "false":
                found |= package_closure(wrapper.parent / ref.include.replace("\\", "/"))
    _CLOSURE[project] = frozenset(found)
    return _CLOSURE[project]


def build_asset_reference_errors(pkg_id: str, project: Path) -> list[str]:
    """The references of a lineup project that hide `build` on the way to a
    BUILD_ASSET_EXTERNALS package: a PackageReference to one, or a nuspec-dependency
    ProjectReference to an Orkeon package whose closure reaches one."""
    errors = []
    for ref in reference_items(project):
        if reference_flows_build(ref):
            continue
        if ref.kind == "Package":
            reached = {ref.include} & BUILD_ASSET_EXTERNALS
        elif is_embedded(ref) or ref.metadata.get("referenceoutputassembly", "").lower() == "false":
            continue  # no nuspec dependency: the package declares the externals itself
        else:
            reached = package_closure(project.parent / ref.include.replace("\\", "/")) & BUILD_ASSET_EXTERNALS
        if reached:
            errors.append(
                f"{pkg_id}: {ref.kind}Reference {ref.include} hides build/ from its consumers, but "
                f"it leads to {sorted(reached)}, whose build/ target delivers what a consumer "
                f"needs: give it PrivateAssets=\"none\" (#368)"
            )
    return errors


def nuspec_build_exclusions(root: ET.Element, projects_by_id: dict[str, Path]) -> list[str]:
    """The nuspec dependencies that hide `build` while leading to a BUILD_ASSET_EXTERNALS
    package: the external itself, or an Orkeon package whose closure reaches one."""
    out = []
    for el in root.iter():
        if strip_ns(el.tag) != "dependency" or nuspec_dependency_flows_build(el):
            continue
        dep = el.attrib.get("id", "")
        project = projects_by_id.get(dep)
        reached = {dep} & BUILD_ASSET_EXTERNALS
        if project is not None:
            reached |= package_closure(project) & BUILD_ASSET_EXTERNALS
        if reached:
            out.append(dep)
    return sorted(out)

# The canonical NuGet.org lineup (PUB-25 — docs/reference/publication-matrix.md is
# the source of truth this mirrors). Order matters for the push: `Orkeon` first,
# because every other lineup package depends on it and NuGet orders nothing.
LINEUP = [
    "Orkeon",
    "Orkeon.Tools",
    "Orkeon.Rag.Onnx",
    "Orkeon.Rag.Onnx.Model",
    "Orkeon.Tools.Embeddings.Local",
    "Orkeon.Constants.Cli",
    "Orkeon.Scripting",
    "Orkeon.Scripting.Cli",
    "Orkeon.Forge",
    "Orkeon.Compliance.Vfs",
    "Orkeon.Interop.AgentFramework",
    "Orkeon.Interop.AgentCli",
    "Orkeon.Hosting.Aspire",
    "Orkeon.Cli.Abstractions",
    "Orkeon.Cli.TerminalGui",
    "Orkeon.Templates",
]

# Packable, but deliberately GitHub Packages only — never pushed to NuGet.org.
GITHUB_PACKAGES_ONLY = {"Orkeon.ConsoleApp", "Orkeon.Generators"}


def nuspec_of(nupkg: Path) -> ET.Element:
    with zipfile.ZipFile(nupkg) as z:
        name = next(n for n in z.namelist() if n.endswith(".nuspec") and "/" not in n)
        return ET.fromstring(z.read(name))


def strip_ns(tag: str) -> str:
    return tag.split("}", 1)[-1]


def nuspec_deps(root: ET.Element) -> set[str]:
    return {
        el.attrib["id"]
        for el in root.iter()
        if strip_ns(el.tag) == "dependency"
    }


def embedded_lib_assemblies(nupkg: Path) -> set[str]:
    with zipfile.ZipFile(nupkg) as z:
        return {
            Path(n).stem
            for n in z.namelist()
            if n.startswith("lib/") and n.endswith(".dll")
        }


def csproj_refs(path: Path, kind: str) -> list[str]:
    text = path.read_text()
    return re.findall(rf'<{kind}Reference Include="([^"]+)"', text)


def embedded_projects(packaging_csproj: Path) -> list[Path]:
    """The projects `packaging_csproj` embeds: its ProjectReferences with PrivateAssets `all`,
    given as an attribute or as a child element."""
    return [
        (packaging_csproj.parent / ref.include.replace("\\", "/")).resolve()
        for ref in reference_items(packaging_csproj)
        if ref.kind == "Project" and is_embedded(ref)
    ]


def project_references(text: str) -> list[tuple[str, str]]:
    return [(m.group(1), m.group(2))
            for m in re.finditer(r'<ProjectReference Include="([^"]+)"([^>]*)/?>', text)]


def referenced_projects(project: Path) -> list[Path]:
    """The projects `project` really carries at runtime. A reference marked
    ReferenceOutputAssembly="false" (the source generators, the VFS analyzer) contributes
    no assembly and no package dependency, so it is not part of the shipping closure."""
    out: list[Path] = []
    for include, attributes in project_references(project.read_text(encoding="utf-8")):
        if 'ReferenceOutputAssembly="false"' in attributes:
            continue
        out.append((project.parent / include.replace("\\", "/")).resolve())
    return out


def transitive_projects(roots: list[Path]) -> set[Path]:
    """`roots` plus every project they reach through ProjectReferences.

    Embedding is transitive: an embedded assembly needs the assemblies it references and
    the external packages they declare, none of which the packaging csproj lists. Walking
    only the first level is what let a whole subtree escape both the drift union and the
    ships-nowhere assertion."""
    seen: set[Path] = set()
    queue = list(roots)
    while queue:
        project = queue.pop()
        if project in seen or not project.is_file():
            continue
        seen.add(project)
        queue.extend(referenced_projects(project))
    return seen


def external_union(projects: list[Path]) -> set[str]:
    union: set[str] = set()
    for p in transitive_projects(projects):
        union |= set(csproj_refs(p, "Package"))
    return union - NON_FLOWING


def packaging_dependencies(packaging_csproj: Path) -> set[str]:
    """The lineup packaging projects `packaging_csproj` takes a nuspec dependency on - its
    ProjectReferences to another PACKAGING project without PrivateAssets="all" - and theirs,
    transitively. `Orkeon.Scripting` depends on `Orkeon.Tools` and
    `Orkeon.Tools.Embeddings.Local` as well as on `Orkeon` (#229)."""
    by_path = {csproj.resolve(): pkg_id for pkg_id, csproj in PACKAGING.items()}
    found: set[str] = set()
    queue = [packaging_csproj]
    while queue:
        project = queue.pop()
        for include, attributes in project_references(project.read_text(encoding="utf-8")):
            if 'PrivateAssets="all"' in attributes:
                continue
            target = (project.parent / include.replace("\\", "/")).resolve()
            dep = by_path.get(target) or wrapped_lineup_id(target)
            if dep is not None and dep not in found:
                found.add(dep)
                queue.append(PACKAGING[dep])
    return found


def wrapped_lineup_id(project: Path) -> str | None:
    """The lineup id of a wrapper whose wrapped project is `project`, else None. A wrapper's
    public id is applied at pack time, so a nuspec dependency on it is spelled by referencing
    the wrapped project itself, whose restore name is that id."""
    if not project.is_file():
        return None
    pkg_id = package_id(project, project.read_text(encoding="utf-8"))
    wrapper = PACKAGING.get(pkg_id)
    if wrapper is None or wrapper.resolve() == project.resolve():
        return None
    return pkg_id if project in embedded_projects(wrapper) else None


def direct_lineup_projects(packaging_csproj: Path) -> list[Path]:
    """The library projects packed straight from their own csproj that `packaging_csproj`
    takes a nuspec dependency on: a ProjectReference without PrivateAssets="all" to a
    packable project that is neither a packaging project nor wrapped by one
    (`Orkeon.Constants.Cli`, `Orkeon.Cli.Abstractions`)."""
    packaging = {csproj.resolve() for csproj in PACKAGING.values()}
    out: list[Path] = []
    for include, attributes in project_references(packaging_csproj.read_text(encoding="utf-8")):
        if 'PrivateAssets="all"' in attributes:
            continue
        target = (packaging_csproj.parent / include.replace("\\", "/")).resolve()
        if target in packaging or not target.is_file() or wrapped_lineup_id(target) is not None:
            continue
        if is_packable(target.read_text(encoding="utf-8")):
            out.append(target)
    return out


def provided_by_dependencies(packaging_csproj: Path) -> tuple[set[str], set[str]]:
    """What the lineup packages `packaging_csproj` depends on already carry: the externals
    they declare, and the assemblies they embed. The `Orkeon` umbrella counts for every
    package, since each one depends on it. A package packed straight from its project
    carries its own assembly and, through its own nuspec, its project closure and their
    externals."""
    deps = packaging_dependencies(packaging_csproj) | {"Orkeon"}
    externals: set[str] = set()
    assemblies: set[str] = set()
    direct = direct_lineup_projects(packaging_csproj)
    for dep in deps:
        externals |= set(csproj_refs(PACKAGING[dep], "Package"))
        assemblies |= {p.stem for p in embedded_projects(PACKAGING[dep])}
        direct += direct_lineup_projects(PACKAGING[dep])
    externals |= external_union(direct)
    assemblies |= {p.stem for p in transitive_projects(direct)}
    return externals, assemblies


# --- source mode: csproj-only checks, runnable on a pull request -------------------------

def src_projects() -> list[Path]:
    return [
        f for f in (REPO / "src").rglob("*.csproj")
        if not any(part in ("obj", "bin", "obj-linux") for part in f.parts)
    ]


def msbuild_property(text: str, name: str) -> str | None:
    m = re.search(rf"<{name}>([^<]*)</{name}>", text)
    return m.group(1).strip() if m else None


def is_packable(text: str) -> bool:
    return (msbuild_property(text, "IsPackable") or "true").lower() != "false"


def package_id(path: Path, text: str) -> str:
    """The id this project publishes under. The two wrappers set PackageId inside a
    pack-time target (their public id collides with the wrapped project's restore
    identity), so take the last literal found anywhere in the file."""
    ids = re.findall(r"<PackageId>([^<]+)</PackageId>", text)
    return ids[-1].strip() if ids else path.stem


# --- friends across packages: exact ranges (#534) ----------------------------------------

def without_comments(text: str) -> str:
    return re.sub(r"<!--.*?-->", "", text, flags=re.S)


_PROPERTY = re.compile(r"<([A-Za-z_][\w.-]*)(?:\s[^>]*)?>([^<]*)</\1>")
_REFERENCE = re.compile(r"\$\(([^)]*)\)")


def directory_build_files(project: Path, root: Path) -> list[Path]:
    """The Directory.Build.props/.targets files above `project`, up to `root`, outermost first.
    All of them, imported or not: a friend declared in any of them counts (fail closed)."""
    out: list[Path] = []
    folder = project.parent.resolve()
    root = root.resolve()
    while True:
        for name in ("Directory.Build.targets", "Directory.Build.props"):
            if (folder / name).is_file():
                out.append(folder / name)
        if folder == root or root not in folder.parents:
            break
        folder = folder.parent
    return list(reversed(out))


def project_properties(project: Path, texts: list[str]) -> dict[str, str]:
    """The literal properties `texts` define (Directory.Build files first, the project last, the
    later definition winning) plus the ones MSBuild derives from the file name. Conditions are
    ignored: good enough to resolve an assembly name or a friend, and what cannot be resolved is
    reported, never skipped."""
    props = {"msbuildprojectname": project.stem}
    for text in texts:
        for name, value in _PROPERTY.findall(without_comments(text)):
            if not name.startswith("_") and value.strip():
                props[name.lower()] = value.strip()
    props.setdefault("assemblyname", "$(MSBuildProjectName)")
    props.setdefault("rootnamespace", "$(MSBuildProjectName)")
    return props


def expand(value: str, props: dict[str, str]) -> str | None:
    """`value` with its `$(Name)` references resolved, or None when one cannot be."""
    def sub(m: re.Match[str]) -> str:
        return props.get(m.group(1).strip().lower(), m.group(0))
    for _ in range(10):
        if "$(" not in value:
            return value
        expanded = _REFERENCE.sub(sub, value)
        if expanded == value:
            return None
        value = expanded
    return None


def assembly_name(path: Path, text: str, root: Path = REPO) -> str:
    """The name the compiler gives the assembly, which is what InternalsVisibleTo names."""
    own = msbuild_property(without_comments(text), "AssemblyName")
    if own is None:
        return path.stem
    texts = [f.read_text(encoding="utf-8") for f in directory_build_files(path, root)] + [text]
    return expand(own, project_properties(path, texts)) or path.stem


_IVT_ATTRIBUTE_TYPES = {
    "internalsvisibleto",
    "internalsvisibletoattribute",
    "system.runtime.compilerservices.internalsvisibleto",
    "system.runtime.compilerservices.internalsvisibletoattribute",
}
_IVT_SOURCE = re.compile(
    r"\[\s*assembly\s*:\s*(?:global::)?(?:System\.Runtime\.CompilerServices\.)?"
    r"InternalsVisibleTo(?:Attribute)?\s*\(([^)]*)\)")


def friend_name(raw: str) -> str:
    """An InternalsVisibleTo argument without its `, PublicKey=...` part."""
    return raw.split(",", 1)[0].strip()


def declared_friends(text: str) -> list[str]:
    """The raw InternalsVisibleTo friends an MSBuild file declares: `<InternalsVisibleTo
    Include=...>` items (either quote style, `;`-separated) and `<AssemblyAttribute
    Include="System.Runtime.CompilerServices.InternalsVisibleToAttribute">` items, their
    `_Parameter1` a child element or an attribute. Raises ET.ParseError on unreadable XML."""
    raw: list[str] = []
    for el in ET.fromstring(text).iter():
        tag = strip_ns(el.tag)
        include = el.attrib.get("Include", "").strip()
        if tag == "InternalsVisibleTo" and include:
            raw += [n for n in (n.strip() for n in include.split(";")) if n]
        elif tag == "AssemblyAttribute" and include.lower() in _IVT_ATTRIBUTE_TYPES:
            params = [c.text or "" for c in el if strip_ns(c.tag) == "_Parameter1"]
            raw.append((params[0] if params else el.attrib.get("_Parameter1", "")).strip())
    return raw


def internals_visible_to(project: Path, text: str, root: Path = REPO) -> tuple[list[str], list[str]]:
    """The friend assemblies `project` declares, and the declarations that cannot be resolved.

    Read from the project, every Directory.Build.props/.targets above it (declared_friends) and the
    `[assembly: InternalsVisibleTo("...")]` attributes of its C# sources. A `$(...)` that does not
    resolve to a literal, an empty friend, or a source attribute whose argument is not a string
    literal is an error, never a skip: an unknown friend may be another package's."""
    files = directory_build_files(project, root) + [project]
    texts = [f.read_text(encoding="utf-8") for f in files[:-1]] + [text]
    props = project_properties(project, texts)
    props["assemblyname"] = assembly_name(project, text, root)
    friends: list[str] = []
    errors: list[str] = []
    for origin, source_text in zip(files, texts):
        try:
            raw = declared_friends(source_text)
        except ET.ParseError as e:
            errors.append(f"{origin}: not readable as XML ({e}), so its friends cannot be checked (#534)")
            continue
        for name in raw:
            resolved = expand(name, props)
            if resolved is None or not friend_name(resolved):
                errors.append(f"{origin}: InternalsVisibleTo {name!r} cannot be resolved to an assembly "
                              f"name, so whether it crosses a package cannot be checked (#534)")
            else:
                friends.append(friend_name(resolved))
    for source in sorted(project.parent.rglob("*.cs")):
        if any(part in ("obj", "bin", "obj-linux") for part in source.relative_to(project.parent).parts):
            continue
        for argument in _IVT_SOURCE.findall(source.read_text(encoding="utf-8", errors="replace")):
            m = re.fullmatch(r'\s*@?"([^"]*)"\s*', argument)
            if m is None or not friend_name(m.group(1)):
                errors.append(f"{source}: [assembly: InternalsVisibleTo({argument.strip()})] is not a "
                              f"string literal, so whether it crosses a package cannot be checked (#534)")
            else:
                friends.append(friend_name(m.group(1)))
    return friends, errors


def shipping_packages(texts: dict[Path, str], root: Path = REPO) -> dict[str, set[str]]:
    """The library packages each src assembly ships in, by assembly name: every lineup wrapper that
    embeds it, and its own PackageId when it is packed straight from its csproj. A tool package
    (PackAsTool) is left out: it carries its whole publish output at one version, so nothing in it
    can meet another version of itself; so is an assembly no package ships (tests, executables)."""
    owner: dict[str, set[str]] = {}
    wrappers = {csproj.resolve() for csproj in PACKAGING.values()}
    for pkg_id, csproj in PACKAGING.items():
        for embedded in embedded_projects(csproj):
            text = texts.get(embedded)
            if text is not None:
                owner.setdefault(assembly_name(embedded, text, root), set()).add(pkg_id)
    for path, text in texts.items():
        if path in wrappers or not is_packable(text):
            continue
        if (msbuild_property(text, "PackAsTool") or "false").lower() == "true":
            continue
        owner.setdefault(assembly_name(path, text, root), set()).add(package_id(path, text))
    return owner


class FriendPair(NamedTuple):
    """`friend`, shipped in `friend_package`, uses internals of `granting`, shipped in
    `granting_package`: the first package depends on the second at the exact version."""
    friend_package: str
    granting_package: str
    granting: str
    friend: str


def cross_package_friends(owner: dict[str, set[str]], friends: dict[str, list[str]]) -> list[FriendPair]:
    """Every pair of packages an InternalsVisibleTo crosses. An assembly shipped in two packages is
    checked against each; a friend no library package ships (a test project, an executable, a tool
    package) and a friend in the same package make no pair."""
    pairs: set[FriendPair] = set()
    for granting, names in friends.items():
        for granting_package in owner.get(granting, set()):
            for friend in set(names):
                for friend_package in owner.get(friend, set()):
                    if friend_package != granting_package:
                        pairs.add(FriendPair(friend_package, granting_package, granting, friend))
    return sorted(pairs)


def reference_package(project: Path, ref: Reference, texts: dict[Path, str]) -> str | None:
    """The lineup package a nuspec-dependency ProjectReference of `project` stands for."""
    target = (project.parent / ref.include.replace("\\", "/")).resolve()
    by_path = {csproj.resolve(): pkg_id for pkg_id, csproj in PACKAGING.items()}
    if target in by_path:
        return by_path[target]
    wrapped = wrapped_lineup_id(target)
    if wrapped is not None:
        return wrapped
    text = texts.get(target)
    if text is not None and is_packable(text):
        return package_id(target, text)
    return None


def exact_dependencies(project: Path, texts: dict[Path, str]) -> dict[str, bool]:
    """The lineup packages `project` takes a nuspec dependency on, each with whether its
    reference is marked OrkeonExactVersion="true" (an attribute or a child element). A package
    referenced twice (two items, one under a condition) is exact only when every item is."""
    out: dict[str, bool] = {}
    for ref in reference_items(project):
        if ref.kind != "Project" or is_embedded(ref):
            continue
        if ref.metadata.get("referenceoutputassembly", "").lower() == "false":
            continue
        dep = reference_package(project, ref, texts)
        if dep is not None:
            exact = ref.metadata.get("orkeonexactversion", "").strip().lower() == "true"
            out[dep] = out.get(dep, True) and exact
    return out


def exact_reference_errors(pairs: list[FriendPair], dependencies: dict[str, dict[str, bool]]) -> list[str]:
    """Source side: the package that uses internals of another references it with
    OrkeonExactVersion="true", which src/Directory.Build.targets packs as `[x]`."""
    errors = []
    for pair in pairs:
        deps = dependencies.get(pair.friend_package, {})
        uses = (f"{pair.friend_package}: {pair.friend} uses internals of {pair.granting} "
                f"(InternalsVisibleTo), which ships in {pair.granting_package}")
        if pair.granting_package not in deps:
            errors.append(
                f"{uses}, but {pair.friend_package} takes no direct dependency on "
                f"{pair.granting_package} to pin: add a ProjectReference to it with "
                f"OrkeonExactVersion=\"true\", or drop the InternalsVisibleTo (#534)")
        elif not deps[pair.granting_package]:
            errors.append(
                f"{uses}, but its reference to {pair.granting_package} is a minimum range: mark it "
                f"OrkeonExactVersion=\"true\" so the nuspec pins [version] - a consumer pairing other "
                f"versions would hit a missing internal at run time (#534)")
    return errors


def nuspec_ranges(root: ET.Element) -> dict[str, str]:
    """The version range of each nuspec dependency, by id. A dependency stated in several
    target framework groups with different ranges gives them all, joined by " | ": no group
    hides another, and the joined text is never an exact range."""
    found: dict[str, set[str]] = {}
    for el in root.iter():
        if strip_ns(el.tag) == "dependency" and "id" in el.attrib:
            found.setdefault(el.attrib["id"], set()).add(el.attrib.get("version", ""))
    return {dep: " | ".join(sorted(ranges)) for dep, ranges in found.items()}


def nuspec_version(root: ET.Element) -> str:
    el = root.find(".//{*}metadata/{*}version")
    return (el.text or "").strip() if el is not None else ""


def exact_range_errors(pairs: list[FriendPair], ranges: dict[str, dict[str, str]],
                       versions: dict[str, str]) -> list[str]:
    """Artifacts side: the packed nuspec of the friend's package depends on the granting package
    at `[x]`, x the version that package was packed at (its own version when it is not there:
    the lineup ships in lockstep). `ranges` and `versions` are by package id."""
    errors = []
    for friend_package, granting_package in sorted({(p.friend_package, p.granting_package) for p in pairs}):
        if friend_package not in ranges:
            continue
        expected = f"[{versions.get(granting_package) or versions.get(friend_package, '')}]"
        actual = ranges[friend_package].get(granting_package)
        if actual != expected:
            errors.append(
                f"{friend_package}: uses internals of {granting_package}, but its nuspec depends on it "
                f"at {actual!r}, not the exact range {expected!r} (#534)")
    return errors


def friend_pairs(texts: dict[Path, str], root: Path = REPO) -> tuple[list[FriendPair], list[str]]:
    """The cross-package friend pairs of the projects of `texts` (resolved path -> text), and the
    friend declarations that cannot be read."""
    errors: list[str] = []
    friends: dict[str, list[str]] = {}
    for path, text in texts.items():
        found, unresolved = internals_visible_to(path, text, root)
        friends.setdefault(assembly_name(path, text, root), []).extend(found)
        errors += unresolved
    return cross_package_friends(shipping_packages(texts, root), friends), errors


def source_errors(lineup: list[str]) -> list[str]:
    """Every closure guarantee the csproj files alone can prove. No pack, no build."""
    errors: list[str] = []
    text_of: dict[Path, str] = {}
    packable: dict[str, Path] = {}
    for f in src_projects():
        text = f.read_text(encoding="utf-8")
        text_of[f.resolve()] = text
        if not is_packable(text):
            continue
        pkg_id = package_id(f, text)
        if pkg_id in packable:
            errors.append(
                f"two src projects pack the same PackageId {pkg_id}: "
                f"{packable[pkg_id].relative_to(REPO)} and {f.relative_to(REPO)}"
            )
        packable[pkg_id] = f

    # 1. Every lineup id must actually be produced by a packable project.
    for pkg_id in lineup:
        if pkg_id not in packable:
            errors.append(
                f"lineup package {pkg_id} is produced by no packable project under src/ "
                f"(nothing would be pushed for it)"
            )

    # 2. No packable project outside the two declared feeds -- a new IsPackable project
    #    is a distribution decision, recorded in docs/reference/publication-matrix.md.
    stray = sorted(set(packable) - set(lineup) - GITHUB_PACKAGES_ONLY)
    if stray:
        errors.append(
            f"packable src projects outside the declared feeds: {stray} -- add them to the "
            f"lineup (or GITHUB_PACKAGES_ONLY) and to docs/reference/publication-matrix.md, "
            f"or set IsPackable=false"
        )

    # 3. Restorability, read off the ProjectReferences: a reference WITHOUT
    #    PrivateAssets="all" becomes a nuspec dependency, so its package must be in
    #    the lineup -- this is the rc.1/rc.2 NU1101 shape, one pack earlier.
    for pkg_id in lineup:
        project = packable.get(pkg_id)
        if project is None:
            continue
        text = text_of[project.resolve()]
        if (msbuild_property(text, "PackAsTool") or "false").lower() == "true":
            continue  # a tool package carries its whole publish output; no nuspec deps
        for include, attributes in project_references(text):
            if 'PrivateAssets="all"' in attributes:
                continue  # embedded assembly, not a dependency
            target = (project.parent / include.replace("\\", "/")).resolve()
            target_text = text_of.get(target)
            if target_text is None:
                errors.append(f"{pkg_id}: ProjectReference {include} resolves outside src/")
                continue
            if not is_packable(target_text) and wrapped_lineup_id(target) is None:
                errors.append(
                    f"{pkg_id}: references {target.stem} without PrivateAssets=\"all\", but that "
                    f"project is IsPackable=false -- the reference yields neither a nuspec "
                    f"dependency nor an embedded assembly, so the assembly ships nowhere"
                )
                continue
            dep = package_id(target, target_text)
            if dep not in lineup:
                errors.append(
                    f"{pkg_id}: would declare a nuspec dependency on {dep}, which is outside "
                    f"the lineup (NU1101 for consumers)"
                )

    # 4. Umbrella drift, source side: the hand-declared externals of a packaging project
    #    against the union its embedded projects actually require. Same computation the
    #    artifacts mode runs against the nuspec -- the nuspec externals ARE these
    #    PackageReferences, so this half needs no nupkg.
    for pkg_id, csproj in PACKAGING.items():
        declared = set(csproj_refs(csproj, "Package"))
        union = external_union(embedded_projects(csproj))
        if pkg_id != "Orkeon":
            union -= provided_by_dependencies(csproj)[0]  # carried by its lineup dependencies
        undeclared = sorted(union - declared)
        if undeclared:
            errors.append(
                f"{pkg_id}: external dependencies of embedded assemblies missing from "
                f"{csproj.relative_to(REPO)} (runtime FileNotFoundException for consumers): "
                f"{undeclared}"
            )
    for pkg_id in PACKAGING:
        if pkg_id not in lineup:
            errors.append(f"PACKAGING declares {pkg_id}, which is not in the lineup")

    # 5. Transitive embedding closure: an assembly an embedded one reaches through its own
    #    ProjectReferences must itself ship somewhere the consumer restores -- either
    #    embedded in the same package, or in a lineup package it takes a nuspec dependency
    #    on: the `Orkeon` umbrella for every one, `Orkeon.Tools` and the opt-ins it names. Anything else restores fine and then throws
    #    FileNotFoundException on first use. Check 3 covers the packaging projects' own
    #    references; this covers everything below them.
    for pkg_id, csproj in PACKAGING.items():
        own = embedded_projects(csproj)
        shipped = {p.stem for p in own} | provided_by_dependencies(csproj)[1]
        orphans = sorted({p.stem for p in transitive_projects(own)} - shipped)
        if orphans:
            errors.append(
                f"{pkg_id}: embedded assemblies reference {orphans}, which are embedded "
                f"neither here nor in a lineup package it depends on -- the assembly ships nowhere "
                f"(FileNotFoundException for consumers). Add it to an embedded set, or stop "
                f"referencing it"
            )

    # 6. Externals whose build/ assets a consumer needs flow them, through every link of the
    #    lineup that leads to them (#368).
    for pkg_id in lineup:
        project = packable.get(pkg_id)
        if project is None:
            continue
        if (msbuild_property(text_of[project.resolve()], "PackAsTool") or "false").lower() == "true":
            continue  # a tool package carries its whole publish output; no nuspec deps
        errors.extend(build_asset_reference_errors(pkg_id, project))

    # 7. A package whose assemblies use internals of another package's (InternalsVisibleTo)
    #    depends on that package at the exact version (#534).
    pairs, unreadable = friend_pairs(text_of)
    errors += unreadable
    dependencies = {pkg_id: exact_dependencies(project, text_of)
                    for pkg_id, project in packable.items() if pkg_id in lineup}
    errors += exact_reference_errors(pairs, dependencies)

    return errors


def lineup_projects() -> dict[str, Path]:
    """The project each packable PackageId under src/ is packed from."""
    out: dict[str, Path] = {}
    for f in src_projects():
        text = f.read_text(encoding="utf-8")
        if is_packable(text):
            out[package_id(f, text)] = f
    return out


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--artifacts",
                    help="directory of packed .nupkg files (omit with --source-only)")
    ap.add_argument("--lineup", nargs="+", default=LINEUP,
                    help="PackageIds pushed to the public feed (default: LINEUP)")
    ap.add_argument("--source-only", action="store_true",
                    help="run the csproj-only checks; no pack, no build, no artifacts")
    args = ap.parse_args()

    if args.source_only:
        errors = source_errors(list(args.lineup))
        for e in errors:
            print(f"::error::check-package-closure: {e}")
        if errors:
            return 1
        print(f"check-package-closure (source) passed - lineup {sorted(args.lineup)} "
              f"is declared, closed and free of umbrella drift")
        return 0

    if not args.artifacts:
        ap.error("--artifacts is required unless --source-only is given")
    artifacts = Path(args.artifacts)
    lineup = set(args.lineup)
    errors: list[str] = source_errors(list(args.lineup))

    nupkgs: dict[str, Path] = {}
    for f in artifacts.glob("*.nupkg"):
        pkg_id = nuspec_of(f).find(".//{*}id")
        nupkgs[pkg_id.text] = f  # type: ignore[union-attr]

    missing = lineup - nupkgs.keys()
    if missing:
        errors.append(f"lineup packages not found in {artifacts}/: {sorted(missing)}")

    # 1. Restorability of the public lineup
    for pkg_id in sorted(lineup & nupkgs.keys()):
        deps = nuspec_deps(nuspec_of(nupkgs[pkg_id]))
        orphan = {d for d in deps if d.startswith("Orkeon") and d not in lineup}
        if orphan:
            errors.append(
                f"{pkg_id}: depends on Orkeon packages outside the lineup "
                f"(NU1101 for consumers): {sorted(orphan)}"
            )

    # 1b. No dependency hides the build/ target of a BUILD_ASSET_EXTERNALS package (#368)
    projects_by_id = lineup_projects()
    for pkg_id in sorted(lineup & nupkgs.keys()):
        excluded = nuspec_build_exclusions(nuspec_of(nupkgs[pkg_id]), projects_by_id)
        if excluded:
            errors.append(
                f"{pkg_id}: the nuspec excludes Build from {excluded}, which lead to "
                f"{sorted(BUILD_ASSET_EXTERNALS)}, whose build/ target delivers what a consumer "
                f"needs (#368)"
            )

    # 2. Umbrella drift: nuspec externals vs recomputed union of embedded csproj
    for pkg_id, csproj in PACKAGING.items():
        if pkg_id not in nupkgs:
            continue
        root = nuspec_of(nupkgs[pkg_id])
        deps = nuspec_deps(root)
        embedded = embedded_projects(csproj)
        expected_assemblies = {p.stem for p in embedded}
        actual_assemblies = embedded_lib_assemblies(nupkgs[pkg_id])
        if expected_assemblies != actual_assemblies:
            errors.append(
                f"{pkg_id}: embedded assemblies drifted — "
                f"missing {sorted(expected_assemblies - actual_assemblies)}, "
                f"unexpected {sorted(actual_assemblies - expected_assemblies)}"
            )
        union = external_union(embedded)
        if pkg_id != "Orkeon":
            union -= provided_by_dependencies(csproj)[0]  # carried by its lineup dependencies
        undeclared = {u for u in union if u not in deps}
        if undeclared:
            errors.append(
                f"{pkg_id}: external dependencies of embedded assemblies missing from the "
                f"nuspec (runtime FileNotFoundException for consumers): {sorted(undeclared)}"
            )

    # 3. A package that uses internals of another depends on it at [its version] (#534)
    texts = {f.resolve(): f.read_text(encoding="utf-8") for f in src_projects()}
    pairs, _ = friend_pairs(texts)  # unreadable friends are already reported by source_errors
    nuspecs = {pkg_id: nuspec_of(path) for pkg_id, path in nupkgs.items()}
    errors += exact_range_errors(
        pairs,
        {pkg_id: nuspec_ranges(root) for pkg_id, root in nuspecs.items()},
        {pkg_id: nuspec_version(root) for pkg_id, root in nuspecs.items()},
    )

    if errors:
        for e in errors:
            print(f"::error::check-package-closure: {e}")
        return 1
    print(f"check-package-closure passed — lineup {sorted(lineup)} is restorable, umbrellas in sync")
    return 0


if __name__ == "__main__":
    sys.exit(main())
