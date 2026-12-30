---
status: accepted
---

# Coder workspaces start from an image built from the dotfiles, on a rolling tag

A Coder workspace start spent 375 seconds in the dotfiles script on 2026-12-29, 299 of them in the
APM sync, and kept 9.7 GB of mise tools in a home volume that Longhorn stores three times. We build
a **Coder workspace image** (GLOSSARY.md) on the forge, in `home-operations/coder-workspace`, that
already holds the dotfiles' mise tools and the APM output. It is rebuilt nightly when those change.

Four choices here look odd without the reason:

- **Tools live outside `/home/coder`.** The home volume is mounted over that path and hides anything
  the image keeps there. mise searches its system install directory as well as the home one.
- **The dotfiles are still pulled at every start.** The image is only a head start. If the pulled
  dotfiles want newer skills than the image has, the sync runs in the background.
- **The build never gets the persona's age key.** The persona's APM manifest is encrypted in the
  dotfiles, but it only names two public folders of that repository, so the build carries its own
  list. Agents can merge to the image's repository, so a key there would be readable by any of them.
- **Templates use `latest`, not a digest.** Every other estate image is pinned. Here a start is
  meant to be an update, and the stock Coder images were already used that way.

## Consequences

- Whoever can write to that repository, or holds the shared `estate-images` push token, decides what
  runs beside a workspace owner's OpenBao login and SSH key. That was accepted for convenience;
  `ownerOnlyMain` in `stacks/system/forgejo-app-repos.ts` narrows the first half.
- If the forge's registry is down, a workspace on this image may not start. The stock Coder images
  stay in the menu for that.

## Considered options

- **Tools only, no APM output.** Rejected: it leaves the slowest step where it was.
- **Everything from the image, no live dotfiles.** Rejected: edits made in a workspace would not be
  in a git checkout, and every dotfiles change would wait for a build.
- **Build it in this repository**, beside `images/pulumi-workspace`. Works as well; a repository of
  its own was preferred.
