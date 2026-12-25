#!/usr/bin/env bash
set -euo pipefail

[[ "$BUILD_KEY" =~ ^[0-9a-f]{64}$ ]]
tag="ci-v1-$BUILD_KEY"
asset=bagetter-linux-x64.tar.gz
export GH_REPO="$GITHUB_REPOSITORY"
work="$RUNNER_TEMP/ci-release"
mkdir -p "$work"
cd "$work"
test -f "$asset"
sha256sum "$asset" > "$asset.sha256"

# The tag endpoint does not return drafts. Listing authenticated releases finds
# both drafts and published releases; any API error must stop the operation.
find_release() {
  gh api --paginate --slurp "repos/$GITHUB_REPOSITORY/releases?per_page=100" > releases.json
  jq -e 'type == "array" and all(.[]; type == "array")' releases.json > /dev/null
  jq --arg tag "$tag" '[.[][] | select(.tag_name == $tag)]' releases.json > matches.json
  count=$(jq 'length' matches.json)
  if [ "$count" -gt 1 ]; then echo "Duplicate release tag: $tag" >&2; exit 1; fi
}
find_release
if [ "$count" -eq 0 ]; then
  gh release create "$tag" --target "$GITHUB_SHA" --title "$tag" --draft --prerelease --latest=false
  find_release
  if [ "$count" -ne 1 ]; then echo "Created release not found: $tag" >&2; exit 1; fi
fi
release_id=$(jq -er '.[0].id | select(type == "number")' matches.json)
gh api "repos/$GITHUB_REPOSITORY/releases/$release_id" > release.json
jq -e --arg tag "$tag" '.tag_name == $tag and .prerelease == true and (.draft | type == "boolean")' release.json > /dev/null

draft=$(jq -r '.draft' release.json)
mkdir existing
for name in "$asset" "$asset.sha256"; do
  count=$(jq --arg name "$name" '[.assets[] | select(.name == $name)] | length' release.json)
  if [ "$count" -gt 1 ]; then echo "Duplicate release asset: $name" >&2; exit 1; fi
  if [ "$count" -eq 1 ]; then
    gh release download "$tag" --pattern "$name" --dir existing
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
  if [ ! -f "existing/$name" ]; then gh release upload "$tag" "$name"; fi
done

# Verify the bytes actually stored by GitHub before making the draft visible.
mkdir verified
gh release download "$tag" --pattern "$asset" --pattern "$asset.sha256" --dir verified
(cd verified && sha256sum --check "$asset.sha256")
cmp "$asset" "verified/$asset"
if [ "$draft" = true ]; then gh release edit "$tag" --draft=false --latest=false; fi
