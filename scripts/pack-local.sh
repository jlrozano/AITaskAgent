#!/usr/bin/env bash
# Packs the framework for a consumer repository that commits the packages it builds against (for example Software-Engineering-Studio):
#   - .nupkg files of the engine, the LLM providers (Claude Code, Copilot CLI, OpenAI, Gemini), FileTools, the llm-config server
#     (Extensions.Llm.AspNetCore), the agent coordinator (Extensions.Agents) and the fake claude and copilot CLIs into
#     <consumer>/packages/nuget/;
#   - npm pack .tgz files of the front-end kits (Web/chat, Web/llm-config) into <consumer>/packages/npm/.
# Every run uses ONE new version, 0.1.0-dev.<yyyyMMddHHmm>, for all packages: the NuGet cache never serves stale bits for a version it
# has already seen, so a version must never be reused. Project references between framework projects become package dependencies with
# that same version. Previous versions are removed from both folders, so the consumer only keeps the current one.
# Then it points the consumer at the new version: <AITaskFrameworkVersion> in its Directory.Build.props and the file:...tgz references
# in its tracked package.json files. Run `npm install` in those front ends afterwards to refresh their package-lock.json.
# The package ids are the published ones (docs/RELEASING.md): the providers and tools are AITaskAgent.Extensions.Llm.* since 0.1.0. A
# consumer that still references the old ids (ClaudeCodeLlmService, OpenAILLmService, ...) gets its tracked .csproj/.props/.targets
# rewritten to the new ids; the fake CLIs keep their ids (test support, never published).
#
# Usage: scripts/pack-local.sh <consumer-repo-root>
set -euo pipefail

if [ $# -ne 1 ]; then
  echo "usage: $0 <consumer-repo-root>" >&2
  exit 2
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
consumer="$(cd "$1" && pwd)"
version="0.1.0-dev.$(date +%Y%m%d%H%M)"
nuget_out="$consumer/packages/nuget"
npm_out="$consumer/packages/npm"
mkdir -p "$nuget_out" "$npm_out"

if compgen -G "$nuget_out/*.$version.nupkg" > /dev/null; then
  echo "pack-local: version $version already exists in $nuget_out; wait a minute and run again (a version is never reused)." >&2
  exit 1
fi

projects=(
  AITaskAgent.Abstractions
  AITaskAgent.Core
  AITaskAgent.Extensions.Llm
  AITaskAgent.Extensions.Llm.AspNetCore
  AITaskAgent.Extensions.Agents
  AITaskAgent.Yaml
  AITaskAgent.NugetLoader
  ClaudeCodeLlmService
  CopilotCliLlmService
  OpenAILLmService
  GeminiLlmService
  FileTools
  ClaudeCodeLlmService.FakeClaude
  CopilotCliLlmService.FakeCopilot
)

# Same properties for restore and pack: the restore records the version of each referenced project, and pack turns it into the
# dependency version. Embedded symbols and sources let a consumer step into framework code without the framework checkout (so no
# separate .snupkg). PackTestSupport makes the fake CLIs packable. _IsPacking is what `dotnet pack` sets by itself; restore and build
# need it here too because they run as separate commands (AITaskAgent.Extensions.Script uses it to keep its worker out of the
# package dependencies).
props=(
  "-p:Version=$version"
  "-p:DebugType=embedded"
  "-p:EmbedAllSources=true"
  "-p:IncludeSymbols=false"
  "-p:PackTestSupport=true"
  "-p:_IsPacking=true"
)

echo "pack-local: version $version"
for p in "${projects[@]}"; do
  csproj="$root/$p/$p.csproj"
  echo "pack-local: dotnet pack $p"
  # A user-level NuGet source that does not answer (NU1801) must not turn into an error under TreatWarningsAsErrors. Audit warnings
  # (NU1902/NU1903) stay errors: a vulnerable dependency must stop the pack.
  dotnet restore "$csproj" --ignore-failed-sources "-p:WarningsNotAsErrors=NU1801" "${props[@]}" --verbosity quiet
  # --no-incremental: an up-to-date Release output built without the properties above (no embedded symbols) must not be reused.
  dotnet build "$csproj" --no-restore --no-incremental -c Release "${props[@]}" --nologo --verbosity quiet
  dotnet pack "$csproj" --no-restore --no-build -c Release -o "$nuget_out" "${props[@]}" --nologo --verbosity quiet
done

# Front-end kits: build, stamp the version in package.json only for npm pack, and always put the original package.json back.
kit_dir=""
kit_backup=""
restore_kit() {
  if [ -n "$kit_backup" ]; then
    cp "$kit_backup" "$kit_dir/package.json"
    rm -f "$kit_backup"
    kit_backup=""
  fi
}
trap restore_kit EXIT

pack_kit() {
  kit_dir="$root/Web/$1"
  kit_backup="$(mktemp)"
  cp "$kit_dir/package.json" "$kit_backup"
  echo "pack-local: npm pack Web/$1"
  local status=0
  set +e
  (
    set -e
    cd "$kit_dir"
    # npm runs package scripts with cmd.exe on Windows, which may not find npm when only the Git Bash shim is on PATH (the kits'
    # build script calls `npm run typecheck`): run them with this bash instead.
    if command -v cygpath > /dev/null 2>&1; then export npm_config_script_shell="$(cygpath -w "$(command -v bash)")"; fi
    if [ ! -d node_modules ]; then npm ci --no-audit --no-fund; fi
    npm run build
    npm pkg set "version=$version"
    npm pack --pack-destination "$npm_out"
  )
  status=$?
  set -e
  restore_kit
  return $status
}
pack_kit chat
pack_kit llm-config

# Keep only the current version.
for f in "$nuget_out"/*.nupkg; do
  case "$f" in *".$version.nupkg") ;; *) rm -f "$f" ;; esac
done
for f in "$npm_out"/*.tgz; do
  case "$f" in *"-$version.tgz") ;; *) rm -f "$f" ;; esac
done

# Point the consumer at the new version.
props_file="$consumer/Directory.Build.props"
if [ -f "$props_file" ] && grep -q "<AITaskFrameworkVersion>" "$props_file"; then
  sed -i -E "s#<AITaskFrameworkVersion>[^<]*</AITaskFrameworkVersion>#<AITaskFrameworkVersion>$version</AITaskFrameworkVersion>#" "$props_file"
  echo "pack-local: updated AITaskFrameworkVersion in $props_file"
fi
# Old package ids (before 0.1.0) -> published ids, in the consumer's tracked MSBuild files. The closing quote keeps
# ClaudeCodeLlmService.FakeClaude and CopilotCliLlmService.FakeCopilot out of the match.
renamed=(
  "ClaudeCodeLlmService=AITaskAgent.Extensions.Llm.ClaudeCode"
  "OpenAILLmService=AITaskAgent.Extensions.Llm.OpenAI"
  "GeminiLlmService=AITaskAgent.Extensions.Llm.Gemini"
  "OllamaLlmService=AITaskAgent.Extensions.Llm.Ollama"
  "CopilotCliLlmService=AITaskAgent.Extensions.Llm.CopilotCli"
  "FileTools=AITaskAgent.Extensions.Llm.FileTools"
  "McpIntegration=AITaskAgent.Extensions.Llm.Mcp"
)
if git -C "$consumer" rev-parse --is-inside-work-tree > /dev/null 2>&1; then
  while IFS= read -r mf; do
    for pair in "${renamed[@]}"; do
      old="${pair%%=*}"
      new="${pair#*=}"
      if grep -q "PackageReference Include=\"$old\"" "$consumer/$mf"; then
        sed -i -E "s#(PackageReference Include=\")$old\"#\1$new\"#g" "$consumer/$mf"
        echo "pack-local: $mf: package $old -> $new"
      fi
    done
  done < <(git -C "$consumer" ls-files '*.csproj' '*.props' '*.targets')
  while IFS= read -r pj; do
    if grep -qE "packages/npm/(jlrozano-)?aitaskagent-" "$consumer/$pj"; then
      sed -i -E "s#(packages/npm/)(jlrozano-)?aitaskagent-(chat|llm-config)-[^\"]*\.tgz#\1jlrozano-aitaskagent-\3-$version.tgz#g" "$consumer/$pj"
      echo "pack-local: updated kit references in $pj (run npm install there)"
    fi
  done < <(git -C "$consumer" ls-files '*package.json')
fi

echo "pack-local: done, version $version"
ls -1 "$nuget_out" "$npm_out"
