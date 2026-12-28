#!/usr/bin/env python3
"""Check what the .NET client package contains and write the sample of its README as a program (specification 010).

    inspect.py FEED COMMIT PROGRAM CHECKOUT
"""
import io
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ElementTree
import zipfile

NAME = "Rystem.CommunicationServices.Client"
REPOSITORY = "KeyserDSoze/Rystem.CommunicationServices"


def require(condition, message):
    if not condition:
        sys.exit("package check failed: " + message)


def only(folder, pattern):
    found = sorted(folder.glob(pattern))
    require(len(found) == 1, f"expected one {pattern}, found {[x.name for x in found]}")
    return found[0]


def inspect(feed, commit, program, checkout):
    with zipfile.ZipFile(only(feed, "*.nupkg")) as package:
        names = set(package.namelist())
        for entry in (f"lib/net10.0/{NAME}.dll", f"lib/net10.0/{NAME}.xml", "README.md", "LICENSE.txt"):
            require(entry in names, f"{entry} is not in the package")
        unexpected = [x for x in names if x.startswith(("lib/", "content", "tools/", "build/")) and
                      not x.startswith(f"lib/net10.0/{NAME}.")]
        require(not unexpected, f"unexpected content: {unexpected}")
        specification = ElementTree.fromstring(package.read(f"{NAME}.nuspec"))
        documentation = package.read(f"lib/net10.0/{NAME}.xml").decode("utf-8-sig")
        readme = package.read("README.md").decode("utf-8-sig")
        library = package.read(f"lib/net10.0/{NAME}.dll")
        terms = package.read("LICENSE.txt").decode("utf-8-sig")
    namespace = {"n": specification.tag[1:specification.tag.index("}")]}
    metadata = specification.find("n:metadata", namespace)
    value = lambda name: (metadata.findtext(f"n:{name}", default="", namespaces=namespace) or "").strip()
    require(value("id") == NAME, "the package id changed")
    require(re.fullmatch(r"0\.\d+\.\d+", value("version")), "the version is 0.x while the server contract may change")
    require(value("description") and value("authors"), "description or authors are missing")
    require(value("readme") == "README.md", "the README is not declared")
    licence = metadata.find("n:license", namespace)
    require(licence is not None and licence.get("type") == "expression" and licence.text == "MIT",
            "the MIT license is not declared")
    require(terms.startswith("MIT License"), "the license file does not carry the MIT text")
    repository = metadata.find("n:repository", namespace)
    require(repository is not None and repository.get("type") == "git" and REPOSITORY in repository.get("url", ""),
            "the repository is not declared")
    require(repository.get("commit") == commit, "the repository commit is not the built one")
    groups = metadata.findall("n:dependencies/n:group", namespace)
    require([x.get("targetFramework") for x in groups] == ["net10.0"], "the target frameworks changed")
    require([x.get("id") for x in groups[0].findall("n:dependency", namespace)] == ["Microsoft.Extensions.Http"],
            "the dependencies changed")
    require(f"T:{NAME}.RystemEmailClient" in documentation, "the XML documentation is empty")

    with zipfile.ZipFile(only(feed, "*.snupkg")) as symbols:
        pdb = symbols.read(f"lib/net10.0/{NAME}.pdb")
    require(pdb.startswith(b"BSJB"), "the symbols are not a portable PDB")
    require(f"https://raw.githubusercontent.com/{REPOSITORY}/{commit}/*".encode() in pdb, "SourceLink is missing")
    require(str(checkout).encode() not in library and str(checkout).encode() not in pdb,
            "the path of the checkout that built it is in the assembly or its symbols")
    require(b'{"documents":{"/_/*":' in pdb, "the source paths are not mapped to a neutral root")

    sample = re.search(r"<!-- sample -->\s*```csharp\n(.*?)\n```", readme, re.DOTALL)
    require(sample, "the README has no sample marked with <!-- sample -->")
    program.write_text(sample.group(1) + "\n", encoding="utf-8")
    print(f"{value('id')} {value('version')}: package, symbols, SourceLink and sample found")
    return value("version")


if __name__ == "__main__":
    feed, commit, program, checkout = sys.argv[1:5]
    version = inspect(Path(feed), commit, Path(program), Path(checkout))
    (Path(feed) / "version").write_text(version, encoding="utf-8")
