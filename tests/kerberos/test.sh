#!/bin/bash
# Exit code 0 when every login ends as it should.
kdb5_util create -s -P master-test >/dev/null 2>&1
kadmin.local -q 'addprinc -pw test-password tester' >/dev/null
kadmin.local -q 'addprinc -randkey host/ssh.ssftp.test' >/dev/null
kadmin.local -q 'ktadd host/ssh.ssftp.test' >/dev/null
krb5kdc && /usr/sbin/sshd
failed=0
check() { # name, expected text, arguments
  output=$(/app/Kerberos "${@:3}" 2>&1)
  if grep -q "$2" <<<"$output"; then echo "ok    $1"; else echo "WRONG $1: $output"; failed=1; fi
}
check 'no ticket is refused' '^refused' ssh.ssftp.test tester false
echo test-password | kinit -f tester >/dev/null || failed=1
check 'ticket logs in' '^in as tester 0' ssh.ssftp.test tester false
check 'ticket is delegated' '^in as tester 1' ssh.ssftp.test tester true
check 'another account is refused' '^refused' ssh.ssftp.test root false
exit $failed
