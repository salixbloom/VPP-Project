# shellcheck shell=bash
# Sourced: prints a path in the form that host programs such as dotnet and Docker accept.
host_path() {
    if command -v cygpath >/dev/null; then
        cygpath -am "$1"
    else
        realpath "$1"
    fi
}
