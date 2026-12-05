#!/usr/bin/env python3
"""test-check-doc-claims.py -- Tests of the file enumeration of scripts/check-doc-claims.py.

The gate reads what git would publish: tracked files and new files not yet staged, never
a path .gitignore excludes. A working clone holds ignored trees a CI clone does not (the
third-party checkouts under examples/others/, ~34,000 files) -- walking them cost more
than ten minutes and some 361,000 false reports, locally only, where the gate is needed.

Each test builds a throw-away git repository, points the module's ROOT at it and asks the
enumeration helpers what they see. Standard library only, like the script under test.

Usage:
  python3 scripts/test-check-doc-claims.py
  python3 scripts/test-check-doc-claims.py -v
"""
from __future__ import annotations

import importlib.util
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPTS = Path(__file__).resolve().parent


def _load_gate():
    spec = importlib.util.spec_from_file_location(
        "check_doc_claims", SCRIPTS / "check-doc-claims.py")
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


gate = _load_gate()

LEAK = "See backstage/tasks/secret.md for the plan.\n"


def _git(root: Path, *args: str) -> None:
    subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@t", *args],
                   cwd=root, check=True, capture_output=True)


class GitEnumerationTests(unittest.TestCase):
    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="doc-claims-"))
        self._saved_root = gate.ROOT
        gate.ROOT = self.root
        gate.ERRORS.clear()
        _git(self.root, "init", "-q")
        self.write(".gitignore", "/examples/others/*\n!/examples/others/README.md\n/docs/scratch.md\n/src/Lib/Local.cs\n")
        self.write("docs/tracked.md", LEAK)
        self.write("examples/others/README.md", "Third-party corpora.\n")
        self.write("src/Lib/Tracked.cs", "// tracked\n")
        _git(self.root, "add", "-A")
        _git(self.root, "commit", "-q", "-m", "seed")
        # After the commit: one new file git would add, two it never will.
        self.write("docs/new.md", LEAK)
        self.write("docs/scratch.md", LEAK)
        self.write("examples/others/vendor/README.md", LEAK)
        self.write("examples/others/vendor/src/Vendor.cs", "// ignored\n")
        self.write("src/Lib/obj/Generated.cs", "// build output\n")
        self.write("src/Lib/Local.cs", "// ignored\n")
        self.write("src/Lib/New.cs", "// new\n")

    def tearDown(self) -> None:
        gate.ROOT = self._saved_root
        gate.ERRORS.clear()
        shutil.rmtree(self.root, ignore_errors=True)

    def write(self, rel: str, text: str) -> None:
        path = self.root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def rels(self, paths) -> set[str]:
        return {Path(p).relative_to(self.root).as_posix() if Path(p).is_absolute() else str(p)
                for p in paths}

    def test_git_files_lists_tracked_and_new_files_never_ignored_ones(self) -> None:
        seen = self.rels(gate.git_files(self.root / "src", (".cs",)))
        self.assertEqual({"src/Lib/Tracked.cs", "src/Lib/New.cs"}, seen)

    def test_known_md_files_skip_ignored_paths(self) -> None:
        seen = set(gate.known_md_files())
        self.assertIn("docs/tracked.md", seen)
        self.assertIn("docs/new.md", seen)
        self.assertIn("examples/others/README.md", seen)
        self.assertNotIn("docs/scratch.md", seen)
        self.assertNotIn("examples/others/vendor/README.md", seen)

    def test_a_false_claim_in_an_ignored_file_is_not_reported(self) -> None:
        gate.check_private_submodule_leaks()
        reported = "\n".join(gate.ERRORS)
        self.assertNotIn("docs/scratch.md", reported)
        self.assertNotIn("examples/others/vendor", reported)

    def test_a_false_claim_in_a_new_unstaged_file_is_reported(self) -> None:
        gate.check_private_submodule_leaks()
        reported = "\n".join(gate.ERRORS)
        self.assertIn("docs/new.md:1", reported)
        self.assertIn("docs/tracked.md:1", reported)

    def test_a_deleted_but_still_tracked_file_is_not_listed(self) -> None:
        (self.root / "src/Lib/Tracked.cs").unlink()
        seen = self.rels(gate.git_files(self.root / "src", (".cs",)))
        self.assertEqual({"src/Lib/New.cs"}, seen)


class DocsCountTests(unittest.TestCase):
    """The counts written in prose and in trees on any docs page, against the code."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="doc-claims-counts-"))
        self._saved_root = gate.ROOT
        gate.ROOT = self.root
        gate.ERRORS.clear()
        _git(self.root, "init", "-q")
        for n in ("Llm", "FileSystem", "Protocol"):
            self.write(f"src/constants/Orkeon.Constants.{n}/Orkeon.Constants.{n}.csproj", "<Project/>")
        refs = lambda names, kind: "".join(
            f'<ProjectReference Include="..\\..\\x\\Orkeon.{kind}.{n}\\Orkeon.{kind}.{n}.csproj" PrivateAssets="all" />'
            for n in names)
        self.write("src/packaging/Orkeon/Orkeon.csproj", f"<Project>{refs(['Llm', 'FileSystem'], 'Constants')}</Project>")
        self.write("src/packaging/Orkeon.Tools/Orkeon.Tools.csproj",
                   f"<Project>{refs(['Code', 'Data', 'Web'], 'Tools')}</Project>")
        for n in ("Forge", "Rag.Onnx"):
            self.write(f"src/packaging/Orkeon.{n}/Orkeon.{n}.Package.csproj", "<Project/>")
        _git(self.root, "add", "-A")

    def tearDown(self) -> None:
        gate.ROOT = self._saved_root
        gate.ERRORS.clear()
        shutil.rmtree(self.root, ignore_errors=True)

    def write(self, rel: str, text: str) -> None:
        path = self.root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def errors_for(self, text: str, rel: str = "docs/page.md") -> str:
        self.write(rel, text)
        gate.ERRORS.clear()
        gate._GIT_LISTING.clear()  # the listing is cached per ROOT; this test adds files between calls
        gate.check_docs_counts(tools=120, src_projects=50, test_projects=38)
        return "\n".join(gate.ERRORS)

    def test_truths_are_read_from_the_code(self) -> None:
        self.assertEqual(3, gate.gt_constants_satellites())
        self.assertEqual(2, gate.gt_umbrella_satellites())
        self.assertEqual(3, gate.gt_tool_families())
        self.assertEqual(2, gate.gt_opt_in_wrappers())

    def test_exact_claims_pass(self) -> None:
        text = ("120 built-in tool classes, **120** outils intégrés, 120 tools by category.\n"
                "src/    # 50 projects\ntests/  # 38 projets\n"
                "three built-in tool families, trois familles d'outils, the three `Orkeon.Tools.<family>` projects\n"
                "two `Orkeon.Constants.*` satellites, three zero-dependency constants satellites\n")
        self.assertEqual("", self.errors_for(text))

    def test_a_stale_opt_in_wrapper_count_is_reported_in_both_languages(self) -> None:
        self.assertEqual("", self.errors_for("Orkeon, Orkeon.Tools, 2 opt-in wrappers and Orkeon.Templates"))
        self.assertIn("'7'", self.errors_for("Orkeon, Orkeon.Tools, 7 opt-in wrappers"))
        (self.root / "docs/page.md").unlink()
        self.assertIn("docs/fr/page.md:1", self.errors_for("7 enveloppes optionnelles", "docs/fr/page.md"))

    def test_a_stale_built_in_tool_count_is_reported_in_both_languages(self) -> None:
        self.assertIn("docs/page.md:1", self.errors_for("102 built-in tools"))
        (self.root / "docs/page.md").unlink()
        self.assertIn("docs/fr/page.md:1", self.errors_for("102 outils intégrés", "docs/fr/page.md"))

    def test_a_stale_tool_total_by_category_is_reported(self) -> None:
        self.assertIn("'99'", self.errors_for("99 tools by category"))

    def test_the_tool_families_of_a_package_are_not_the_built_in_total(self) -> None:
        self.assertEqual("", self.errors_for("The three built-in tool families"))

    def test_a_stale_project_count_in_a_tree_is_reported(self) -> None:
        self.assertIn("'48'", self.errors_for("src/    # 48 projects"))
        self.assertIn("'36'", self.errors_for("tests/  # 36 projets"))

    def test_a_stale_satellite_count_is_reported_with_a_number_word(self) -> None:
        self.assertIn("'seven'", self.errors_for("the seven `Orkeon.Constants.*` satellites"))

    def test_a_stale_family_count_is_reported(self) -> None:
        self.assertIn("'eight'", self.errors_for("The eight built-in tool families"))
        self.assertIn("'huit'", self.errors_for("les huit familles d'outils"))
        self.assertIn("'nine'", self.errors_for("the nine `Orkeon.Tools.<family>` projects"))

    def test_a_singular_or_a_partitive_is_not_a_count(self) -> None:
        text = ("replace one built-in tool with yours; un outil intégré\n"
                "lives in a satellite, vit dans un satellite, one of the satellites, un des satellites\n")
        self.assertEqual("", self.errors_for(text))

    def test_the_adr_index_is_checked_like_any_page(self) -> None:
        self.assertIn("'seven'", self.errors_for("seven satellites", "docs/adr/README.md"))

    def test_adrs_keep_the_numbers_of_their_day(self) -> None:
        self.assertEqual("", self.errors_for("49 src and 102 built-in tools", "docs/adr/ADR-099.md"))
        self.assertEqual("", self.errors_for("102 built-in tools", "docs/fr/adr/ADR-099.md"))


class VersionMentionTests(unittest.TestCase):
    def test_a_release_candidate_is_a_version_mention(self) -> None:
        for line in ("install 1.0.0-rc.7", "the rc.7 cut", "1.0.0~rc.2 on apt"):
            self.assertIsNotNone(gate.VERSION_MENTION.search(line), line)

    def test_a_final_version_after_the_product_name_is_a_version_mention(self) -> None:
        for line in ("Orkeon 1.0.0 ships it", "since Orkeon v1.2.3"):
            self.assertIsNotNone(gate.VERSION_MENTION.search(line), line)

    def test_a_final_version_after_a_package_id_a_flag_or_markup_is_a_version_mention(self) -> None:
        for line in ("add Orkeon.Hosting 1.0.0", "it prints orkeon 1.0.0", "Orkeon **1.0.0** is out",
                     "npx Orkeon@1.0.0", "dotnet add package Orkeon --version 1.0.0",
                     "Orkeon.Scripting.Cli v1.2.3"):
            self.assertIsNotNone(gate.VERSION_MENTION.search(line), line)

    def test_a_pre_1_0_line_is_a_version_mention(self) -> None:
        for line in ("version `0.9.x-beta`", "| <= 0.9.x (beta) | no |"):
            self.assertIsNotNone(gate.VERSION_MENTION.search(line), line)

    def test_a_version_next_to_the_name_but_not_after_it_is_not_one(self) -> None:
        for line in ("`Orkeon` `1.0.0` (the MCP client's protocol version)",
                     "orkeon-archive-keyring_2026.10.04_all.deb", "Orkeon on .NET 10.0"):
            self.assertIsNone(gate.VERSION_MENTION.search(line), line)

    def test_a_bare_final_version_is_not_one(self) -> None:
        for line in ('"version": "1.0.0"', "`1.0.1-dev.<n>` after `1.0.0`", "range [1.0.0,2.0.0)"):
            self.assertIsNone(gate.VERSION_MENTION.search(line), line)


class TagOrderTests(unittest.TestCase):
    """The newest `v*` tag is the one the version order puts last: a final release comes after
    its own release candidates, whatever the order the tags were created in."""

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="doc-claims-tags-"))
        self._saved_root = gate.ROOT
        gate.ROOT = self.root
        gate.ERRORS.clear()
        _git(self.root, "init", "-q")
        _git(self.root, "commit", "-q", "--allow-empty", "-m", "seed")

    def tearDown(self) -> None:
        gate.ROOT = self._saved_root
        gate.ERRORS.clear()
        shutil.rmtree(self.root, ignore_errors=True)

    def tag(self, *names: str) -> None:
        for name in names:
            _git(self.root, "tag", name)

    def test_a_final_release_is_newer_than_its_release_candidates(self) -> None:
        self.tag("v1.0.0-rc.9", "v1.0.0-rc.10", "v1.0.0")
        self.assertEqual(["v1.0.0", "v1.0.0-rc.10", "v1.0.0-rc.9"], gate.git_tags())

    def test_the_tagged_final_version_passes_next_to_its_release_candidates(self) -> None:
        self.tag("v1.0.0-rc.7", "v1.0.0")
        gate.check_tag_matches_version("1.0.0")
        self.assertEqual([], gate.ERRORS)

    def test_a_version_left_behind_a_newer_tag_is_reported(self) -> None:
        self.tag("v1.0.0", "v1.0.1-rc.1")
        gate.check_tag_matches_version("1.0.0")
        self.assertEqual(1, len(gate.ERRORS))
        self.assertIn("v1.0.1-rc.1 is newer", gate.ERRORS[0])

    def test_a_clone_without_tags_proves_nothing(self) -> None:
        gate.check_tag_matches_version("1.0.0")
        self.assertEqual([], gate.ERRORS)


class ExactFriendRangeTests(unittest.TestCase):
    """The closure gate makes a package that uses internals of another (InternalsVisibleTo) depend
    on it at the exact version: a minimum range lets a consumer pair versions and meet a missing
    internal at run time (#534)."""

    closure = gate.load_closure_module()
    OWNER = {
        "Orkeon.Infrastructure": {"Orkeon"},
        "Orkeon.Domain": {"Orkeon"},
        "Orkeon.Hosting": {"Orkeon.Scripting"},
        "Orkeon.Forge": {"Orkeon.Forge"},
    }

    def setUp(self) -> None:
        self.root = Path(tempfile.mkdtemp(prefix="closure-friends-"))
        self.addCleanup(shutil.rmtree, self.root, True)

    def project(self, rel: str, text: str) -> Path:
        path = self.root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
        return path

    def friends_of(self, path: Path) -> tuple[list[str], list[str]]:
        return self.closure.internals_visible_to(path, path.read_text(encoding="utf-8"), self.root)

    def pairs(self, friends: dict[str, list[str]], owner=None):
        return self.closure.cross_package_friends(owner or self.OWNER, friends)

    def test_a_friend_without_an_exact_range_is_refused(self) -> None:
        pairs = self.pairs({"Orkeon.Infrastructure": ["Orkeon.Forge"]})
        errors = self.closure.exact_reference_errors(pairs, {"Orkeon.Forge": {"Orkeon": False}})
        self.assertEqual(1, len(errors))
        self.assertIn("Orkeon.Forge uses internals of Orkeon.Infrastructure", errors[0])
        self.assertIn("minimum range", errors[0])

    def test_a_friend_with_an_exact_range_passes(self) -> None:
        pairs = self.pairs({"Orkeon.Infrastructure": ["Orkeon.Forge"]})
        self.assertEqual([], self.closure.exact_reference_errors(pairs, {"Orkeon.Forge": {"Orkeon": True}}))

    def test_a_friend_package_with_no_reference_to_pin_is_refused(self) -> None:
        pairs = self.pairs({"Orkeon.Hosting": ["Orkeon.Forge"]})
        errors = self.closure.exact_reference_errors(pairs, {"Orkeon.Forge": {"Orkeon": True}})
        self.assertEqual(1, len(errors))
        self.assertIn("no direct dependency on Orkeon.Scripting", errors[0])

    def test_a_same_package_test_or_executable_friend_makes_no_pair(self) -> None:
        friends = {"Orkeon.Domain": ["Orkeon.Infrastructure", "Orkeon.Domain.Tests", "orkeon-host"]}
        self.assertEqual([], self.pairs(friends))

    def test_an_assembly_shipped_in_two_packages_is_checked_against_each(self) -> None:
        owner = dict(self.OWNER, **{"Orkeon.Domain": {"Orkeon", "Orkeon.Other"}})
        pairs = self.pairs({"Orkeon.Domain": ["Orkeon.Forge"]}, owner)
        self.assertEqual({"Orkeon", "Orkeon.Other"}, {p.granting_package for p in pairs})
        errors = self.closure.exact_reference_errors(pairs, {"Orkeon.Forge": {"Orkeon": True}})
        self.assertEqual(1, len(errors))
        self.assertIn("Orkeon.Other", errors[0])

    def test_a_packed_minimum_range_is_refused(self) -> None:
        pairs = self.pairs({"Orkeon.Infrastructure": ["Orkeon.Forge"]})
        versions = {"Orkeon": "2.0.0", "Orkeon.Forge": "2.0.0"}
        errors = self.closure.exact_range_errors(pairs, {"Orkeon.Forge": {"Orkeon": "2.0.0"}}, versions)
        self.assertEqual(1, len(errors))
        self.assertIn("not the exact range '[2.0.0]'", errors[0])
        self.assertEqual([], self.closure.exact_range_errors(
            pairs, {"Orkeon.Forge": {"Orkeon": "[2.0.0]"}}, versions))

    def test_both_item_forms_and_directory_build_files_are_read(self) -> None:
        self.project("Directory.Build.props",
                     "<Project><ItemGroup><InternalsVisibleTo Include='$(AssemblyName).Tests' />"
                     "</ItemGroup></Project>")
        path = self.project("src/Lib/Lib.csproj", (
            "<Project>\n"
            "  <!-- <InternalsVisibleTo Include=\"Commented.Out\" /> -->\n"
            "  <PropertyGroup><AssemblyName>lib-x</AssemblyName></PropertyGroup>\n"
            "  <ItemGroup>\n"
            "    <InternalsVisibleTo Include='Single.Quoted' />\n"
            "    <AssemblyAttribute Include=\"System.Runtime.CompilerServices.InternalsVisibleToAttribute\">\n"
            "      <_Parameter1>Attribute.Friend, PublicKey=00</_Parameter1>\n"
            "    </AssemblyAttribute>\n"
            "  </ItemGroup>\n"
            "</Project>\n"))
        (path.parent / "AssemblyInfo.cs").write_text(
            '[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Source.Friend")]\n', encoding="utf-8")
        friends, errors = self.friends_of(path)
        self.assertEqual([], errors)
        self.assertEqual({"lib-x.Tests", "Single.Quoted", "Attribute.Friend", "Source.Friend"}, set(friends))

    def test_an_unresolvable_friend_is_an_error_not_a_skip(self) -> None:
        path = self.project("src/Lib/Lib.csproj",
                            "<Project><ItemGroup><InternalsVisibleTo Include=\"$(FriendOfNoOne)\" />"
                            "</ItemGroup></Project>")
        (path.parent / "AssemblyInfo.cs").write_text(
            "[assembly: InternalsVisibleTo(FriendConstant)]\n", encoding="utf-8")
        friends, errors = self.friends_of(path)
        self.assertEqual([], friends)
        self.assertEqual(2, len(errors))
        self.assertIn("'$(FriendOfNoOne)' cannot be resolved", errors[0])
        self.assertIn("is not a string literal", errors[1])

    def test_exact_and_private_assets_are_read_from_child_elements(self) -> None:
        self.project("src/Dep/Dep.csproj", "<Project><PropertyGroup><PackageId>Dep</PackageId>"
                                            "</PropertyGroup></Project>")
        self.project("src/Inner/Inner.csproj", "<Project />")
        path = self.project("src/Pkg/Pkg.csproj", (
            "<Project><ItemGroup>\n"
            "  <ProjectReference Include=\"..\\Dep\\Dep.csproj\"><OrkeonExactVersion>true</OrkeonExactVersion>"
            "</ProjectReference>\n"
            "  <ProjectReference Include=\"..\\Inner\\Inner.csproj\"><PrivateAssets>all</PrivateAssets>"
            "</ProjectReference>\n"
            "</ItemGroup></Project>\n"))
        texts = {p.resolve(): p.read_text(encoding="utf-8") for p in self.root.rglob("*.csproj")}
        self.assertEqual({"Dep": True}, self.closure.exact_dependencies(path, texts))
        self.assertEqual([(self.root / "src/Inner/Inner.csproj").resolve()],
                         self.closure.embedded_projects(path))

    def test_one_exact_reference_does_not_hide_a_second_minimum_one(self) -> None:
        self.project("src/Dep/Dep.csproj", "<Project><PropertyGroup><PackageId>Dep</PackageId>"
                                            "</PropertyGroup></Project>")
        path = self.project("src/Pkg/Pkg.csproj", (
            "<Project><ItemGroup>\n"
            "  <ProjectReference Include=\"..\\Dep\\Dep.csproj\" OrkeonExactVersion=\"true\" />\n"
            "  <ProjectReference Include=\"..\\Dep\\Dep.csproj\" Condition=\"'$(X)' == 'y'\" />\n"
            "</ItemGroup></Project>\n"))
        texts = {p.resolve(): p.read_text(encoding="utf-8") for p in self.root.rglob("*.csproj")}
        self.assertEqual({"Dep": False}, self.closure.exact_dependencies(path, texts))

    def test_a_minimum_range_in_one_framework_group_is_not_hidden_by_another(self) -> None:
        import xml.etree.ElementTree as ET
        root = ET.fromstring(
            "<package><metadata><dependencies>"
            "<group targetFramework='net10.0'><dependency id='Orkeon' version='2.0.0' /></group>"
            "<group targetFramework='net11.0'><dependency id='Orkeon' version='[2.0.0]' /></group>"
            "</dependencies></metadata></package>")
        ranges = self.closure.nuspec_ranges(root)
        self.assertEqual({"Orkeon": "2.0.0 | [2.0.0]"}, ranges)
        pairs = self.pairs({"Orkeon.Infrastructure": ["Orkeon.Forge"]})
        versions = {"Orkeon": "2.0.0", "Orkeon.Forge": "2.0.0"}
        self.assertEqual(1, len(self.closure.exact_range_errors(pairs, {"Orkeon.Forge": ranges}, versions)))

    def test_the_repository_pins_every_friend_package(self) -> None:
        self.assertEqual([], [e for e in self.closure.source_errors(list(self.closure.LINEUP))
                              if "#534" in e])


if __name__ == "__main__":
    unittest.main()
