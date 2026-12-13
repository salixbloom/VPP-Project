#!/usr/bin/env bash
set -euo pipefail

data_dir="$(pwd)/data"
python_image=python@sha256:f77ac9e44ae96ef2c90b8053ea08c31f8be030f824196b0ae4db6d462c84e51f
data_mount="type=bind,source=$data_dir,target=/data"

docker run --rm --user "$(id -u):$(id -g)" --mount "$data_mount" --workdir /data "$python_image" python -B spokane.py download
if [[ ! -f data/raw/nsrdb-kgeg-2021.csv ]]; then
    docker build --file data/Dockerfile.solar --tag spokane-vpp-solar:1 data
    docker run --rm --user "$(id -u):$(id -g)" --mount "$data_mount" --workdir /data spokane-vpp-solar:1 python -B spokane.py download-solar
fi
docker run --rm --user "$(id -u):$(id -g)" --network none --mount "$data_mount" --workdir /data "$python_image" \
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
docker run --rm --user "$(id -u):$(id -g)" --network none --mount "$data_mount,readonly" --workdir /data "$python_image" \
    python -B verify_spokane.py cache/spokane cache/spokane-city
