# The runner image of local CI (.actrc): act's own, plus the ICU data .NET needs. Its culture-invariant mode is not an option here:
# Reqnroll needs en-US and the SDK renames the zh-Hans resources without ICU.
#   docker build -t cronlyn-act .github/act
FROM catthehacker/ubuntu:act-latest
RUN apt-get update && apt-get install -y --no-install-recommends libicu-dev && rm -rf /var/lib/apt/lists/*
