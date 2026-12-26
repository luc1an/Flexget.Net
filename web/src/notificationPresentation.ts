import type { NotificationDelivery } from './executionApi';

/**
 * The operator-facing words of the notification outcomes. An outcome is a secondary effect of an
 * execution: it never describes the Transmission submission and it never changes it.
 */
export const notificationStatusLabels: Record<string, string> = {
  delivered: 'Delivered',
  failed: 'Failed',
  'timed-out': 'Timed out',
  skipped: 'Skipped',
  unsupported: 'Unsupported',
  interrupted: 'Interrupted',
};

/**
 * The word of one notification outcome. An unknown word is never echoed: it is reported as an
 * unknown outcome.
 */
export function notificationStatusLabel(status: string): string {
  return Object.hasOwn(notificationStatusLabels, status)
    ? notificationStatusLabels[status]
    : 'Unknown outcome';
}

/** The colour of one notification outcome. */
export function notificationStatusColor(
  status: string,
): 'success' | 'error' | 'warning' | 'default' {
  switch (status) {
    case 'delivered':
      return 'success';
    case 'failed':
      return 'error';
    case 'timed-out':
    case 'interrupted':
      return 'warning';
    default:
      return 'default';
  }
}

/**
 * The operator message of the stable diagnostic codes of a notification. Every message names the
 * condition without naming a host, an address, a task, a value or a credential.
 */
export const notificationCodeMessages: Record<string, string> = {
  'notification-abort-unsupported':
    'The abort notification is not supported. A controlled execution has no abort event.',
  'notification-cancelled': 'The delivery was cancelled before the remote service answered.',
  'notification-configuration-invalid': 'The notification configuration cannot be used.',
  'notification-delivery-failed': 'The delivery failed before the remote service answered.',
  'notification-email-autofrom-unsupported':
    'The derived sender address is not supported. Configure an explicit sender address.',
  'notification-email-configuration-invalid': 'The email notifier configuration cannot be used.',
  'notification-email-credentials-incomplete':
    'The email notifier needs both a user name and a password.',
  'notification-email-options-templated':
    'A templated option of the email notifier is not supported yet.',
  'notification-email-options-unsupported':
    'The email notifier uses an option that is not supported yet.',
  'notification-mechanism-unsupported': 'This notifier is not supported by this server.',
  'notification-message-invalid': 'The message of the notification is not valid.',
  'notification-message-too-large': 'The message of the notification is too large.',
  'notification-no-matching-entries': 'No entry matched the notification request.',
  'notification-smtp-authentication-failed': 'The SMTP server rejected the credential.',
  'notification-smtp-command-failed': 'The SMTP server rejected a command of the delivery.',
  'notification-smtp-connection-failed': 'The SMTP server could not be reached.',
  'notification-smtp-recipient-rejected': 'The SMTP server rejected the recipient.',
  'notification-smtp-starttls-unsupported': 'The SMTP server does not offer a TLS upgrade.',
  'notification-smtp-timeout': 'The SMTP server did not answer before the timeout.',
  'notification-smtp-tls-failed': 'The TLS handshake with the SMTP server failed.',
  'notification-smtp-tls-required':
    'The credential may only be sent over a protected session. Enable smtp_tls or smtp_ssl.',
  'notification-template-file-unsupported':
    'The template file of the notification is not supported yet.',
  'notification-template-malformed': 'The template of the notification is malformed.',
  'notification-template-missing': 'The template of the notification is missing.',
  'notification-template-too-long': 'The template of the notification is too long.',
  'notification-template-unsupported': 'The template of the notification is not supported yet.',
  'notification-webhook-address-not-allowed':
    'The webhook address is not a public address and was never contacted.',
  'notification-webhook-configuration-invalid': 'The webhook configuration cannot be used.',
  'notification-webhook-connection-failed': 'The webhook endpoint could not be reached.',
  'notification-webhook-host-unresolved': 'The name of the webhook endpoint did not resolve.',
  'notification-webhook-options-templated':
    'A templated option of the webhook notifier is not supported yet.',
  'notification-webhook-options-unsupported':
    'The webhook notifier uses an option that is not supported yet.',
  'notification-webhook-status-error': 'The webhook endpoint answered with an error.',
  'notification-webhook-timeout': 'The webhook endpoint did not answer before the timeout.',
  'notification-webhook-tls-required': 'The webhook address must use HTTPS.',
};

/**
 * The explanation of one notification outcome. A known code has its own message; an unknown code
 * is reported with the detail of the server, and an outcome without both is reported without a
 * detail. The explanation never names a host, an address or a credential.
 */
export function notificationDetail(delivery: NotificationDelivery): string {
  const code = delivery.code;
  if (code != null && Object.hasOwn(notificationCodeMessages, code))
    return notificationCodeMessages[code];
  if (delivery.detail != null && delivery.detail.length > 0) return delivery.detail;
  return 'No further detail was reported.';
}
