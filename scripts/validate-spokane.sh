#!/usr/bin/env bash
set -euo pipefail

data_dir="$(pwd)/data"
container_user="$(id -u):$(id -g)"
if command -v cygpath >/dev/null; then
    data_dir="$(cygpath -am "$data_dir")"
    container_user=0:0 # Git Bash IDs do not own Docker Desktop's bind-mounted files.
    export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'
fi
python_image=python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f
data_mount="type=bind,source=$data_dir,target=/data"

docker run --rm --user "$container_user" --mount "$data_mount" --workdir /data "$python_image" python -B spokane.py download
if [[ ! -f data/raw/nsrdb-kgeg-2021.csv ]]; then
    docker build --file data/Dockerfile.solar --tag spokane-vpp-solar:1 data
    docker run --rm --user "$container_user" --mount "$data_mount" --workdir /data spokane-vpp-solar:1 python -B spokane.py download-solar
fi
docker run --rm --user "$container_user" --network none --mount "$data_mount" --workdir /data "$python_image" \
    sh -ec 'python -B check_pipeline.py && python -B spokane.py build'

builder=(dotnet run --project src/Sim.CityBuilder --configuration Release --no-build --no-restore --)
inputs=data/cache/spokane
package=data/cache/spokane-city
replay=data/cache/spokane-city-repeat
"${builder[@]}" --spokane "$inputs" --out "$package" --seed 1
"${builder[@]}" --verify-spokane "$inputs" --out "$package" --seed 1
"${builder[@]}" --spokane "$inputs" --out "$replay" --seed 1
for file in spokane.city homes.csv grid.csv; do
    cmp "$package/$file" "$replay/$file"
done
docker run --rm --user "$container_user" --network none --mount "$data_mount,readonly" --workdir /data "$python_image" \
    python -B verify_spokane.py cache/spokane cache/spokane-city
