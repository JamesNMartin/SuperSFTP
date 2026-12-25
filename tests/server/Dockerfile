FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends openssh-server vsftpd apache2 openssl perl putty-tools && rm -rf /var/lib/apt/lists/*
RUN useradd -m -s /bin/bash tester && echo 'tester:test-password' | chpasswd && usermod -aG tester www-data
RUN mkdir -p /run/sshd /home/tester/.ssh /srv/dav /var/run/vsftpd/empty && chown -R www-data /srv/dav && chown -R tester /home/tester
RUN openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj /CN=localhost -keyout /etc/ssl/test.key -out /etc/ssl/test.crt
RUN htpasswd -bc /etc/apache2/dav.pw tester test-password && a2enmod dav dav_fs dav_lock auth_basic ssl && a2dissite 000-default
COPY dav.conf /etc/apache2/sites-enabled/dav.conf
COPY vsftpd.conf /etc/vsftpd.conf
COPY start.sh /start.sh
RUN sed -i 's/\r$//' /start.sh /etc/vsftpd.conf && chmod +x /start.sh && echo 'PasswordAuthentication yes\nKbdInteractiveAuthentication yes\nAllowTcpForwarding yes' > /etc/ssh/sshd_config.d/test.conf
EXPOSE 22 21 80 30000-30019
CMD ["/start.sh"]
