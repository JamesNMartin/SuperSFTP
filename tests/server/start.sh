#!/bin/bash
/usr/sbin/sshd
vsftpd /etc/vsftpd.conf &
apachectl start
exec tail -F /var/log/apache2/error.log
