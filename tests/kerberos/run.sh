#!/bin/bash
# Needs Docker and the .NET SDK. Leaves nothing behind but the image.
cd "$(dirname "$0")" || exit 1
rm -rf app && dotnet publish Kerberos.csproj -c Release -o app -v q -nologo || exit 1
docker build -q -t supersftp-kerberos-test . && docker run --rm --hostname ssh.ssftp.test supersftp-kerberos-test
