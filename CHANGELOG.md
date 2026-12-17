# Changelog

Each line is one change a client sees: a case added, changed or retired, or a change of the contract. Newest first.

## Unreleased

- The image is built on the chiseled ASP.NET runtime image and holds its case files compressed: about 62 MB to pull
  instead of about 105 MB. It has no shell and no package manager, so `docker exec <container> sh` fails.

