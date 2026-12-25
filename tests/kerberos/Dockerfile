# A throwaway realm with a key distribution centre and an SSH server. The password is a test value.
FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends krb5-kdc krb5-admin-server krb5-user openssh-server libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
RUN useradd -m -s /bin/bash tester && mkdir -p /run/sshd
RUN printf '[libdefaults]\n default_realm = SSFTP.TEST\n rdns = false\n forwardable = true\n[realms]\n SSFTP.TEST = {\n  kdc = localhost\n  admin_server = localhost\n }\n[domain_realm]\n .ssftp.test = SSFTP.TEST\n' > /etc/krb5.conf
RUN printf 'GSSAPIAuthentication yes\nPasswordAuthentication no\nKbdInteractiveAuthentication no\n' > /etc/ssh/sshd_config.d/kerberos.conf
COPY app /app
COPY test.sh /test.sh
RUN sed -i 's/\r$//' /test.sh && chmod +x /test.sh /app/Kerberos
CMD ["/test.sh"]
