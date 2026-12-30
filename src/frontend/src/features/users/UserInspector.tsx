import { useState } from 'react';
import { Alert, App, Button, Input } from 'antd';
import { isAxiosError } from 'axios';
import { useTranslation } from 'react-i18next';

import {
  useMembershipsCorrectAddress,
  useMembershipsResendInvite,
  useMembershipsRevoke,
  useMembershipsUpdate,
} from '@/api/generated/memberships/memberships';
import { AppRole, InvitationMailState, ProblemCode } from '@/api/generated/schemas';
import { InspectorDrawer } from '@/components/domain/InspectorDrawer';
import { useApiError } from '@/lib/errors';
import { problemOf } from '@/lib/problems';
import { LevelField, OwnerWarning, PersonField } from './fields';
import { MailState } from './MailState';
import { isAddress, linkablePeople, memberName, type Member, type Person } from './usersModel';
import { useStyles } from './Users.styles';

type InspectorProps = {
  member: Member | null;
  members: Member[];
  people: Person[];
  onClose: () => void;
  refresh: () => Promise<unknown>;
};

export function UserInspector({ member, ...props }: InspectorProps) {
  // Keyed: opening another user starts from what is saved, never from a draft.
  return member ? <Inspector key={member.id} member={member} {...props} /> : null;
}

function Inspector({ member, members, people, onClose, refresh }: InspectorProps & { member: Member }) {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const { message, modal } = App.useApp();
  const showApiError = useApiError();

  const savedLevel = member.role ?? AppRole.Viewer;
  const savedPerson = member.resourceId ?? null;
  const [level, setLevel] = useState<AppRole>(savedLevel);
  const [personId, setPersonId] = useState<string | null>(savedPerson);
  const [lastOwner, setLastOwner] = useState(false);

  const dirty = level !== savedLevel || personId !== savedPerson;
  const name = memberName(member);
  const soleOwner =
    savedLevel === AppRole.Owner && members.filter((m) => m.role === AppRole.Owner).length === 1;

  const fail = (e: unknown) => {
    if (problemOf(e)?.code === ProblemCode.LastOwnerRequired) {
      setLastOwner(true);
      return;
    }
    // Somebody else removed them meanwhile: refreshing the list closes this panel.
    if (isAxiosError(e) && e.response?.status === 404) message.warning(t('users.gone'));
    else showApiError(e);
    void refresh();
  };

  const update = useMembershipsUpdate();
  const revoke = useMembershipsRevoke();

  const save = async () => {
    setLastOwner(false);
    try {
      await update.mutateAsync({ id: member.id, data: { role: level, resourceId: personId } });
      await refresh();
      message.success(t('users.toast.saved'));
    } catch (e) {
      fail(e);
    }
  };

  const reset = () => {
    setLevel(savedLevel);
    setPersonId(savedPerson);
    setLastOwner(false);
  };

  const confirmRemoval = () => {
    modal.confirm({
      title: member.isPending
        ? t('users.revokeTitle', { email: name })
        : t('users.removeTitle', { name }),
      content: member.isPending
        ? t('users.revokeBody')
        : member.resourceId
          ? t('users.removeBodyPerson')
          : t('users.removeBody'),
      okText: member.isPending ? t('users.revokeInvite') : t('users.removeUser'),
      okButtonProps: { danger: true },
      cancelText: member.isPending ? t('users.goBack') : t('common.cancel'),
      autoFocusButton: 'cancel',
      onOk: async () => {
        try {
          await revoke.mutateAsync({ id: member.id });
          message.success(member.isPending ? t('users.toast.revoked') : t('users.toast.removed'));
          onClose();
          await refresh();
        } catch (e) {
          fail(e);
        }
      },
    });
  };

  return (
    <InspectorDrawer
      open
      onClose={onClose}
      title={name}
      subtitle={member.isPending ? t('users.pendingInvite') : member.displayName ? member.email : undefined}
      footer={
        dirty ? (
          <>
            <span className={styles.footerNote}>{t('users.unsaved')}</span>
            <Button onClick={reset} disabled={update.isPending}>
              {t('common.cancel')}
            </Button>
            <Button type="primary" loading={update.isPending} onClick={() => void save()}>
              {t('common.save')}
            </Button>
          </>
        ) : undefined
      }
    >
      {member.isPending ? <InvitationBlock member={member} refresh={refresh} onError={fail} /> : null}

      {lastOwner ? (
        <Alert
          className={styles.block}
          type="error"
          showIcon
          message={t('users.lastOwnerTitle')}
          description={t('users.lastOwnerBody')}
          action={
            <Button
              size="small"
              onClick={() => {
                reset();
                void refresh().then(() => message.success(t('users.toast.refreshed')));
              }}
            >
              {t('users.refresh')}
            </Button>
          }
        />
      ) : null}

      <div className={styles.block}>
        <div className={styles.label}>{t('users.level')}</div>
        <LevelField value={level} onChange={setLevel} disabled={!!member.isSelf} />
        {member.isSelf ? (
          <div className={styles.hint}>{soleOwner ? t('users.selfLevelSole') : t('users.selfLevel')}</div>
        ) : level === AppRole.Owner && savedLevel !== AppRole.Owner ? (
          <OwnerWarning />
        ) : null}
      </div>

      <div className={styles.block}>
        <div className={styles.label}>
          {t('users.person')} <span className={styles.optional}>{t('users.optional')}</span>
        </div>
        <PersonField
          value={personId}
          onChange={setPersonId}
          people={linkablePeople(people, members, member)}
        />
      </div>

      <div className={styles.danger}>
        {member.isSelf ? (
          <div className={styles.hint}>{soleOwner ? t('users.selfRemoveSole') : t('users.selfRemove')}</div>
        ) : (
          <Button type="text" danger onClick={confirmRemoval}>
            {member.isPending ? t('users.revokeInvite') : t('users.removeUser')}
          </Button>
        )}
      </div>
    </InspectorDrawer>
  );
}

/** Where the invitation is, and the two things that can be done about it. */
function InvitationBlock({
  member,
  refresh,
  onError,
}: {
  member: Member;
  refresh: () => Promise<unknown>;
  onError: (e: unknown) => void;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const { message } = App.useApp();
  const [address, setAddress] = useState<string | null>(null);
  const [invalid, setInvalid] = useState(false);
  const resend = useMembershipsResendInvite();
  const correct = useMembershipsCorrectAddress();

  const mail = member.invitationMail;
  const failed = mail === InvitationMailState.Failed;

  const run = async (call: () => Promise<unknown>, done: string) => {
    try {
      await call();
      setAddress(null);
      await refresh();
      message.success(done);
    } catch (e) {
      onError(e);
    }
  };

  const sendAgain = (
    <Button
      size="small"
      loading={resend.isPending}
      // One already waiting leaves by itself; a second request would add nothing.
      disabled={mail === InvitationMailState.Queued}
      onClick={() => void run(() => resend.mutateAsync({ id: member.id }), t('users.toast.sending'))}
    >
      {t('users.sendAgain')}
    </Button>
  );

  const submitAddress = () => {
    if (address === null) return;
    if (!isAddress(address)) {
      setInvalid(true);
      return;
    }
    void run(
      () => correct.mutateAsync({ id: member.id, data: { email: address.trim() } }),
      t('users.toast.corrected'),
    );
  };

  return (
    <>
      <div className={styles.block}>
        <div className={styles.label}>{t('users.address')}</div>
        {address === null ? (
          <div className={styles.addressRow}>
            <span>{member.email}</span>
            <Button type="link" size="small" onClick={() => setAddress(member.email ?? '')}>
              {t('users.correct')}
            </Button>
          </div>
        ) : (
          <>
            <Input
              type="email"
              autoFocus
              aria-label={t('users.address')}
              value={address}
              status={invalid ? 'error' : ''}
              onChange={(e) => {
                setAddress(e.target.value);
                setInvalid(false);
              }}
              onPressEnter={submitAddress}
            />
            <div className={styles.hint}>{invalid ? t('users.addressInvalid') : t('users.correctHint')}</div>
            <div className={styles.actions}>
              <Button size="small" onClick={() => setAddress(null)} disabled={correct.isPending}>
                {t('users.leaveAsIs')}
              </Button>
              <Button
                size="small"
                type="primary"
                loading={correct.isPending}
                disabled={address.trim() === member.email}
                onClick={submitAddress}
              >
                {t('users.correctAndSend')}
              </Button>
            </div>
          </>
        )}
      </div>

      <div className={styles.block}>
        <div className={styles.label}>{t('users.invitation')}</div>
        {failed ? (
          <Alert
            type="error"
            showIcon
            message={t('users.mail.failedTitle')}
            description={t('users.mail.failedBody')}
            action={sendAgain}
          />
        ) : (
          <>
            <MailState state={mail} />
            {mail === InvitationMailState.Sent ? (
              <div className={styles.hint}>{t('users.mail.sentHint')}</div>
            ) : mail === InvitationMailState.Retrying ? (
              <div className={styles.hint}>{t('users.mail.retryingHint')}</div>
            ) : null}
            <div className={styles.actions}>{sendAgain}</div>
          </>
        )}
      </div>
    </>
  );
}
