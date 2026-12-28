#!/usr/bin/env bash
# Packs the .NET client, checks what the package contains, installs it from a local feed into a new project, compiles
# the sample of its README and runs it against the real service over TLS (specification 010, 010-SC-006).
# Needs the .NET SDK, python3 and PostgreSQL in TEST_POSTGRES. Publishes nothing.
set -euo pipefail

root=$(cd "$(dirname "$0")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
library="$root/src/sdk/Rystem.CommunicationServices.Client"

# The command the guide documents, with nothing added.
dotnet pack "$library" --configuration Release --output "$work/feed"
mkdir "$work/consumer"
python3 -B "$root/tools/sdk/inspect_package.py" "$work/feed" "$(git -C "$root" rev-parse HEAD)" \
  "$work/consumer/Program.cs" "$root"

version=$(cat "$work/feed/version")
cat > "$work/consumer/consumer.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><RollForward>LatestMajor</RollForward>
    <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="Rystem.CommunicationServices.Client" Version="$version" /></ItemGroup>
</Project>
EOF
# The client comes from the local feed only, and into a package folder of its own so that no earlier build is used.
cat > "$work/consumer/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="$work/feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="Rystem.CommunicationServices.Client" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
NUGET_PACKAGES="$work/packages" dotnet build "$work/consumer" --configuration Release

SDK_SAMPLE="$work/consumer/bin/Release/net10.0/consumer.dll" SDK_SAMPLE_OUTPUT="$work/sample.out" \
  dotnet test "$root/tests/sdk/Client.Tests" --configuration Release --filter FullyQualifiedName~PackageSampleTests
test -s "$work/sample.out"
echo "The sample answered: $(cat "$work/sample.out")"
