import { Badge } from 'antd';
import type { TFunction } from 'i18next';
import { useTranslation } from 'react-i18next';

import { InvitationMailState } from '@/api/generated/schemas';

function mailText(t: TFunction, state: InvitationMailState | undefined): string {
  switch (state) {
    case InvitationMailState.Queued:
      return t('users.mail.queued');
    case InvitationMailState.Sent:
      return t('users.mail.sent');
    case InvitationMailState.Retrying:
    case InvitationMailState.Failed:
      return t('users.mail.failed');
    default:
      return t('users.mail.none');
  }
}

/** Where the invitation mail is. "Sent" is as far as anyone can know: not that it arrived. */
export function MailState({ state }: { state: InvitationMailState | undefined }) {
  const { t } = useTranslation();
  const status =
    state === InvitationMailState.Queued
      ? 'processing'
      : state === InvitationMailState.Sent
        ? 'default'
        : state === undefined
          ? 'warning'
          : 'error';
  return <Badge status={status} text={mailText(t, state)} />;
}
