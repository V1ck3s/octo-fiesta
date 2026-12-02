#!/bin/sh
# Installs the Debian packages listed in EXTRA_PACKAGES (space separated), then starts
# octo-fiesta. Packages already installed are skipped, so restarting the container is quick;
# recreating it installs them again.
# A failed install is reported but does not prevent octo-fiesta from starting.

if [ -n "$EXTRA_PACKAGES" ]; then
    missing=""
    for package in $EXTRA_PACKAGES; do
        if ! dpkg-query -W -f='${Status}' "$package" 2>/dev/null | grep -q "install ok installed"; then
            missing="$missing $package"
        fi
    done

    if [ -n "$missing" ]; then
        echo "Installing extra packages:$missing"
        # shellcheck disable=SC2086 # one argument per package
        if apt-get update -qq \
            && DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends $missing; then
            rm -rf /var/lib/apt/lists/*
            echo "Extra packages installed"
        else
            echo "WARNING: installing extra packages failed (EXTRA_PACKAGES=$EXTRA_PACKAGES), starting without them" >&2
        fi
    fi
fi

exec dotnet octo-fiesta.dll "$@"
