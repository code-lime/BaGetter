#!/usr/bin/env bash
set -euo pipefail

[[ "$BUILD_KEY" =~ ^[0-9a-f]{64}$ ]]
tag="ci-v1-$BUILD_KEY"
asset=bagetter-linux-x64.tar.gz
export GH_HOST=github.com
releases="repos/$GITHUB_REPOSITORY/releases"
work="$RUNNER_TEMP/ci-release"
mkdir -p "$work"
cd "$work"
test -f "$asset"

# Look for a previous run once. A freshly created draft may not be listed yet.
gh api --paginate --slurp "$releases?per_page=100" > releases.json
jq -e 'type == "array" and all(.[]; type == "array")' releases.json > /dev/null
jq --arg tag "$tag" '[.[][] | select(.tag_name == $tag)]' releases.json > matches.json
count=$(jq 'length' matches.json)
if [ "$count" -gt 1 ]; then echo "Duplicate release tag: $tag" >&2; exit 1; fi
if [ "$count" -eq 0 ]; then
  gh api --method POST "$releases" -f tag_name="$tag" -f target_commitish="$GITHUB_SHA" \
    -f name="$tag" -F draft=true -F prerelease=true -f make_latest=false > created.json
  jq -e '.draft == true' created.json > /dev/null
  release_id=$(jq -er '.id | select(type == "number" and . > 0 and . == floor)' created.json)
else
  release_id=$(jq -er '.[0].id | select(type == "number" and . > 0 and . == floor)' matches.json)
fi
release="$releases/$release_id"

read_release() {
  gh api "$release" > release.json
  jq -e --arg tag "$tag" --argjson id "$release_id" '
    .id == $id and .name == $tag and .prerelease == true and
    (.draft | type == "boolean") and (.assets | type == "array") and
    (.tag_name == $tag or (.draft and ((.tag_name // "") | test("^(untagged-[0-9a-f]+)?$"))))
  ' release.json > /dev/null
}

asset_id() {
  jq -er --arg name "$1" '
    [.assets[] | select(.name == $name)] |
    if length == 0 then ""
    elif length > 1 then error("Duplicate release asset: " + $name)
    else .[0] | select(.state == "uploaded") | .id | select(type == "number" and . > 0 and . == floor)
    end
  ' release.json
}

download() {
  gh api "$releases/assets/$1" -H "Accept: application/octet-stream" > "$2"
}

read_release
draft=$(jq -r '.draft' release.json)
mkdir existing
for name in "$asset" "$asset.sha256"; do
  id=$(asset_id "$name")
  if [ -n "$id" ]; then
    download "$id" "existing/$name"
  elif [ "$draft" != true ]; then
    echo "Published release is incomplete: $name" >&2; exit 1
  fi
done

# Reuse an existing draft's archive: builds can differ byte-for-byte across retries.
if [ -f "existing/$asset" ]; then cp "existing/$asset" "$asset"; fi
sha256sum "$asset" > expected.sha256
if [ -f "existing/$asset.sha256" ]; then
  cmp expected.sha256 "existing/$asset.sha256"
else
  cp expected.sha256 "$asset.sha256"
fi
for name in "$asset" "$asset.sha256"; do
  if [ ! -f "existing/$name" ]; then
    gh api --method POST "https://uploads.github.com/$release/assets?name=$name" \
      -H "Content-Type: application/octet-stream" -H "Content-Length: $(stat -c %s "$name")" \
      --input "$name" > /dev/null
  fi
done

# Verify the bytes actually stored by GitHub before making the draft visible.
read_release
jq -e --argjson draft "$draft" '.draft == $draft' release.json > /dev/null
mkdir verified
for name in "$asset" "$asset.sha256"; do
  id=$(asset_id "$name")
  test -n "$id"
  download "$id" "verified/$name"
done
cmp expected.sha256 "verified/$asset.sha256"
(cd verified && sha256sum --check "$asset.sha256")
cmp "$asset" "verified/$asset"
if [ "$draft" = true ]; then
  gh api --method PATCH "$release" -f tag_name="$tag" -f target_commitish="$GITHUB_SHA" \
    -F draft=false -F prerelease=true -f make_latest=false > published.json
  jq -e --arg tag "$tag" --argjson id "$release_id" \
    '.id == $id and .tag_name == $tag and .draft == false and .prerelease == true' published.json > /dev/null
fi
