# Fail closed until a reviewed, trusted-signed and transactional installation
# procedure exists. Retain the historical entry point so old callers fail
# explicitly instead of silently applying a different deployment procedure.
throw 'RemoteIdd installation is disabled in this review branch. Use the unsigned qualification build and obtain independent trusted signing and deployment review. See Native/RemoteIdd/build.md and LEGACY-REMOVAL.md.'
