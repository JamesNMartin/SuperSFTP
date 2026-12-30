#!/bin/bash
# Temporary. The servers of tests/server/Dockerfile and s3.Dockerfile without Docker, on the ports of compose.yaml.
set -e
if [ "$1" = install ]; then
cd "$(dirname "$0")/../../tests/server"
export DEBIAN_FRONTEND=noninteractive
apt-get update -q
apt-get install -yq --no-install-recommends openssh-server vsftpd apache2 openssl perl putty-tools python3-venv ca-certificates >/dev/null
useradd -m -s /bin/bash tester; echo 'tester:test-password' | chpasswd; usermod -aG tester www-data
mkdir -p /run/sshd /home/tester/.ssh /srv/dav /var/run/vsftpd/empty; chown -R www-data /srv/dav; chown -R tester /home/tester
openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj /CN=localhost -keyout /etc/ssl/test.key -out /etc/ssl/test.crt 2>/dev/null
htpasswd -bc /etc/apache2/dav.pw tester test-password; a2enmod dav dav_fs dav_lock auth_basic ssl >/dev/null; a2dissite 000-default >/dev/null
sed 's/\r$//; s/<VirtualHost \*:80>/<VirtualHost *:80 *:8088>/' dav.conf > /etc/apache2/sites-enabled/dav.conf
echo 'Listen 0.0.0.0:8088' >> /etc/apache2/ports.conf
sed 's/\r$//' vsftpd.conf > /etc/vsftpd.conf; echo 'listen_port=2121' >> /etc/vsftpd.conf
printf 'Port 22\nPort 2222\nPasswordAuthentication yes\nKbdInteractiveAuthentication yes\nAllowTcpForwarding yes\n' > /etc/ssh/sshd_config.d/test.conf
python3 -m venv /opt/moto; /opt/moto/bin/pip install -q 'moto[server,s3]'
exit
fi
mkdir -p /run/sshd /var/run/vsftpd/empty
/usr/sbin/sshd
vsftpd /etc/vsftpd.conf &
(. /etc/apache2/envvars; mkdir -p $APACHE_RUN_DIR $APACHE_LOCK_DIR; apache2 -k start) || true
sleep 2; ss -ltn >&2
/opt/moto/bin/moto_server -H 0.0.0.0 -p 9100 >/dev/null 2>&1 &
echo ready > /run/ready
sleep infinity
