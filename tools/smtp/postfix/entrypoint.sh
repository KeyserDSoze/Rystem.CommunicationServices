#!/bin/sh
# Disposable acceptance relay only. Never deploy this image as an Internet relay.
set -eu
mkdir -p /var/mail/lab/first /var/mail/lab/second
chown -R 10000:10000 /var/mail/lab
chmod 0700 /var/mail/lab /var/mail/lab/first /var/mail/lab/second
printf '%s\n' 'first@lab.test first/' 'second@lab.test second/' >/etc/postfix/lab-mailboxes
postmap /etc/postfix/lab-mailboxes
postconf -e \
  'myhostname = relay.lab.test' \
  'myorigin = $myhostname' \
  'inet_interfaces = all' \
  'inet_protocols = ipv4' \
  'mynetworks = 127.0.0.0/8' \
  'mydestination =' \
  'relay_domains =' \
  'virtual_alias_domains =' \
  'virtual_alias_maps =' \
  'virtual_mailbox_domains = lab.test' \
  'virtual_mailbox_maps = hash:/etc/postfix/lab-mailboxes' \
  'virtual_mailbox_base = /var/mail/lab' \
  'virtual_uid_maps = static:10000' \
  'virtual_gid_maps = static:10000' \
  'virtual_minimum_uid = 10000' \
  'virtual_transport = virtual' \
  'local_transport = error:local delivery disabled' \
  'default_transport = error:external delivery disabled' \
  'relay_transport = error:relay delivery disabled' \
  'transport_maps =' \
  'smtpd_relay_restrictions = reject_unauth_destination' \
  'smtpd_recipient_restrictions = reject_unlisted_recipient, reject_unauth_destination' \
  'smtpd_reject_unlisted_recipient = yes' \
  'smtpd_sasl_auth_enable = no' \
  'smtpd_tls_security_level = encrypt' \
  'smtpd_tls_cert_file = /lab/relay.crt' \
  'smtpd_tls_key_file = /lab/relay.key' \
  'smtpd_tls_mandatory_protocols = >=TLSv1.2' \
  'message_size_limit = 262144' \
  'maillog_file = /dev/stdout'
# Separate disposable instance for real deferred-queue evidence. The normal lab
# and its delivery/no-open-relay controls run first, unchanged.
if [ "${POSTFIX_LAB_DEFER:-0}" = 1 ]; then
  # The retry/error transport can reject at smtpd RCPT before enqueue.
  # Route one listed recipient to a separate, loopback-only SMTP failure sink.
  # Dedicated local return path for the real permanent-failure DSN test.
  mkdir -p /var/mail/lab/feedback
  chown 10000:10000 /var/mail/lab/feedback
  chmod 0700 /var/mail/lab/feedback
  printf '%s\n' 'feedback@lab.test feedback/' >>/etc/postfix/lab-mailboxes
  postmap /etc/postfix/lab-mailboxes
  rm -f /run/rystem-lab-hard
  python3 /lab-defer-sink.py &
  # Fail before exposing the test SMTP listener if the sink cannot start.
  python3 /lab-defer-sink.py --probe
  printf '%s\n' 'first@lab.test smtp:[127.0.0.1]:2526' >/etc/postfix/lab-transport
  if [ "${POSTFIX_LAB_MIXED:-0}" = 1 ]; then
    rm -f /run/rystem-lab-secondary-ready /run/rystem-lab-secondary-release
    python3 /lab-defer-sink.py --secondary &
    printf '%s\n' 'second@lab.test smtp:[127.0.0.1]:2527' >>/etc/postfix/lab-transport
  fi
  postmap /etc/postfix/lab-transport
  postconf -e \
    'transport_maps = hash:/etc/postfix/lab-transport' \
    'enable_original_recipient = yes' \
    'backwards_bounce_logfile_compatibility = no' \
    'smtp_tls_security_level = none' \
    'enable_long_queue_ids = yes' \
    'minimal_backoff_time = 600s' \
    'maximal_backoff_time = 600s' \
    'queue_run_delay = 600s' \
    'delay_warning_time = 0h'
fi
# Avoid depending on the distribution's smtpd chroot certificate layout.
postconf -M 'smtp/inet=smtp inet n - n - - smtpd'
postfix check
exec postfix start-fg
