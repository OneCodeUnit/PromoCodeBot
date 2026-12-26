#!/usr/bin/env bash
docker run --rm -i --network none --entrypoint /bin/sh application:ci -s < tests/container-smoke.sh
