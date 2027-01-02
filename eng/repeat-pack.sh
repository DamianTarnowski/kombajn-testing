#!/usr/bin/env bash
# Manual, two-stage NuGet build for a trusted checkout on Linux.
set -euo pipefail
umask 077
export LC_ALL=C.UTF-8
shopt -s nullglob
fail() { printf '%s\n' "$*" >&2; exit 1; }

[[ $# == 2 ]] || fail 'Usage: bash eng/repeat-pack.sh prepare|first|second /absolute/new/work-directory'
phase=$1
case "$phase" in prepare|first|second) ;; *) fail 'Choose prepare, first or second.' ;; esac
[[ $2 == /* && ! -L $2 ]] || fail 'Use an absolute work directory, not a symbolic link.'
repo=$(cd -- "$(dirname -- "$0")/.." && pwd -P)
canonical=https://github.com/DamianTarnowski/kombajn-testing
case "$(git -C "$repo" remote get-url origin)" in
    "$canonical"|"$canonical.git"|git@github.com:DamianTarnowski/kombajn-testing.git) ;;
    *) fail 'Use an official checkout to preserve Source Link provenance.' ;;
esac
[[ -z $(git -C "$repo" status --porcelain) ]] || fail 'Commit or set aside local changes before running the comparison.'
revision=$(git -C "$repo" rev-parse --verify HEAD)
work=$(realpath -m -- "$2")
[[ "$work/" != "$repo/"* ]] || fail 'Keep the work directory outside the checkout.'
if [[ $phase == prepare ]]; then
    mkdir -- "$work"
else
    [[ -f "$work/prepare/checkout/complete" ]] || fail 'Prepare dependencies first.'
    if [[ $phase == second ]]; then
        [[ -f "$work/first/checkout/complete" ]] || fail 'Finish the first build before the second.'
    fi
fi

# Each phase has a separate home and refuses to overwrite an earlier run.
mkdir -- "$work/$phase"
cd -- "$work/$phase"
mkdir home tmp
export HOME=$PWD/home DOTNET_CLI_HOME=$PWD/home TMPDIR=$PWD/tmp
export NUGET_PACKAGES=$PWD/checkout/packages NUGET_HTTP_CACHE_PATH=$PWD/http
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false MSBUILDDISABLENODEREUSE=1

# Use the same committed tree in each phase so that Source Link identifies the exact revision.
git clone --quiet --no-hardlinks --no-checkout -- "$repo" checkout
git -C checkout remote set-url origin "$canonical.git"
git -C checkout checkout --quiet --detach "$revision"
cd checkout
git rev-parse HEAD > sdk-commit.txt
libs=(Kombajn.Scenarios Kombajn.Postgres.SchemaPool)
dotnet --version > sdk.txt
grep -q '^11\.' sdk.txt || fail 'Use the .NET 11 SDK.'
msbuild=(-m:1 -nodeReuse:false -p:UseSharedCompilation=false -p:BuildInParallel=false -p:DisableImplicitLibraryPacksFolder=true)
inputs() {
    sha256sum -- sdk.txt sdk-commit.txt eng/repeat-pack.sh global.json Directory.Build.props LICENSE NOTICE \
        src/*/*.csproj src/*/*.cs src/*/README.md src/*/icon.png src/*/packages.lock.json
    find packages -type f -print0 | LC_ALL=C sort -z | xargs -0 -r sha256sum --
}

if [[ $phase == prepare ]]; then
    for name in "${libs[@]}"; do
        dotnet restore "src/$name/$name.csproj" --configfile "$PWD/NuGet.Config" \
            --use-lock-file --no-http-cache "${msbuild[@]}"
        test -s "src/$name/packages.lock.json"
    done
    dependencies=(packages/*/*/*.nupkg)
    (( ${#dependencies[@]} > 0 )) || fail 'No third-party packages were restored.'
    dotnet nuget verify "${dependencies[@]}" --all --configfile "$PWD/NuGet.Config" \
        --verbosity normal | tee signatures.log
    inputs > inputs.sha256
    touch complete
    printf 'Prepared %d third-party packages. Keep this directory private and unchanged.\n' "${#dependencies[@]}"
    exit 0
fi

# Both builds start from independent copies of the same prepared dependencies.
cp -R -- ../../prepare/checkout/packages .
for name in "${libs[@]}"; do
    cp -- "../../prepare/checkout/src/$name/packages.lock.json" "src/$name/"
done
inputs > inputs.sha256
cmp -- ../../prepare/checkout/inputs.sha256 inputs.sha256
cat > NuGet.Config <<'XML'
<configuration>
  <packageSources>
    <clear />
    <add key="prepared" value="./packages" />
  </packageSources>
</configuration>
XML
for name in "${libs[@]}"; do
    project="src/$name/$name.csproj"
    dotnet restore "$project" --configfile "$PWD/NuGet.Config" --locked-mode --no-http-cache "${msbuild[@]}"
    dotnet pack "$project" --configuration Release --no-restore --output "$PWD/out" \
        -p:DeterministicTimestamp=1798848000 "${msbuild[@]}"
done
inputs > after.sha256
cmp -- inputs.sha256 after.sha256
files=(out/*.nupkg out/*.snupkg)
(( ${#files[@]} == 4 )) || fail 'Expected two packages and two symbol packages.'
for name in "${libs[@]}"; do
    for extension in nupkg snupkg; do
        matches=("out/$name."*."$extension")
        (( ${#matches[@]} == 1 )) || fail "Missing or ambiguous $extension for $name."
    done
done
sha256sum -- "${files[@]}" > outputs.sha256
if [[ $phase == second ]]; then
    cmp -- ../../first/checkout/outputs.sha256 outputs.sha256
    sha256sum --check --strict ../../first/checkout/outputs.sha256
    printf 'Matched all four package files across two builds.\n'
fi
touch complete
