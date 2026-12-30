import { useEffect, useRef, useState } from 'react';
import { Alert, Button, Input, type InputRef } from 'antd';
import { Trans, useTranslation } from 'react-i18next';

import { useMembershipsInvite } from '@/api/generated/memberships/memberships';
import { AppRole, ProblemCode } from '@/api/generated/schemas';
import { InspectorDrawer } from '@/components/domain/InspectorDrawer';
import { useApiError } from '@/lib/errors';
import { problemOf, type Problem } from '@/lib/problems';
import { LevelField, OwnerWarning, PersonField } from './fields';
import { useMembers, usePeople } from './useMembers';
import { isAddress, linkablePeople, personByAddress } from './usersModel';
import { useStyles } from './Users.styles';

export type InvitePanelProps = {
  open: boolean;
  onClose: () => void;
  onOpenMember: (membershipId: string) => void;
  /** The planned person being invited, when that is where the invite starts. */
  person?: { id: string; email: string | null } | undefined;
};

export function InvitePanel({ open, ...props }: InvitePanelProps) {
  // Mounted only while open: every invite starts from an empty form.
  return open ? <Panel {...props} /> : null;
}

function Panel({ onClose, onOpenMember, person }: Omit<InvitePanelProps, 'open'>) {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const showApiError = useApiError();
  const { members, seats, refresh } = useMembers();
  const people = linkablePeople(usePeople(), members);

  const [email, setEmail] = useState(person?.email ?? '');
  const [level, setLevel] = useState<AppRole>(AppRole.Viewer);
  const [personId, setPersonId] = useState<string | null>(person?.id ?? null);
  const [invalid, setInvalid] = useState(false);
  const [refusal, setRefusal] = useState<Problem | null>(null);
  const [created, setCreated] = useState<string | null>(null);
  const invite = useMembershipsInvite();

  const input = useRef<InputRef>(null);
  // After the drawer has slid in: focusing earlier makes the browser scroll it.
  useEffect(() => {
    if (created) return;
    const timer = window.setTimeout(() => input.current?.focus({ preventScroll: true }), 300);
    return () => window.clearTimeout(timer);
  }, [created]);

  const suggested = personByAddress(people, email);

  const submit = async () => {
    if (!isAddress(email)) {
      setInvalid(true);
      return;
    }
    setRefusal(null);
    try {
      await invite.mutateAsync({ data: { email: email.trim(), role: level, resourceId: personId } });
      // First the list, so that the seats left are the real ones.
      await refresh();
      setCreated(email.trim());
    } catch (e) {
      const problem = problemOf(e);
      if (problem?.code === ProblemCode.MembershipExists || problem?.code === ProblemCode.InviteAddressRefused)
        setRefusal(problem);
      else showApiError(e);
      void refresh();
    }
  };

  const another = () => {
    setCreated(null);
    setEmail('');
    setLevel(AppRole.Viewer);
    setPersonId(null);
  };

  if (created)
    return (
      <InspectorDrawer
        open
        onClose={onClose}
        title={t('users.invite')}
        footer={
          <>
            <Button onClick={onClose}>{t('users.close')}</Button>
            {seats.free > 0 ? (
              <Button type="primary" onClick={another}>
                {t('users.inviteAnother')}
              </Button>
            ) : null}
          </>
        }
      >
        <Alert
          type="success"
          showIcon
          message={t('users.createdTitle', { email: created })}
          description={
            <>
              <div>{t('users.createdBody')}</div>
              <div>
                {seats.free === 0
                  ? t('users.seatsNone')
                  : seats.free === 1
                    ? t('users.seatsSingle')
                    : t('users.seatsMany', { n: seats.free })}
              </div>
            </>
          }
        />
      </InspectorDrawer>
    );

  return (
    <InspectorDrawer
      open
      onClose={onClose}
      title={t('users.invite')}
      footer={
        <>
          <span className={styles.footerNote}>
            {seats.free > 0
              ? t('users.afterSending', { used: seats.used + 1, max: seats.max })
              : t('users.seatsNone')}
          </span>
          <Button onClick={onClose} disabled={invite.isPending}>
            {t('common.cancel')}
          </Button>
          <Button
            type="primary"
            loading={invite.isPending}
            disabled={seats.free === 0}
            onClick={() => void submit()}
          >
            {t('users.sendInvite')}
          </Button>
        </>
      }
    >
      <div className={styles.block}>
        <div className={styles.label}>{t('users.address')}</div>
        <Input
          ref={input}
          type="email"
          aria-label={t('users.address')}
          placeholder={t('users.addressPlaceholder')}
          value={email}
          status={invalid || refusal ? 'error' : ''}
          onChange={(e) => {
            setEmail(e.target.value);
            setInvalid(false);
            setRefusal(null);
          }}
          onPressEnter={() => void submit()}
        />
        {invalid ? <div className={styles.hint}>{t('users.addressInvalid')}</div> : null}
        {refusal ? <Refusal problem={refusal} onOpenMember={onOpenMember} /> : null}
        {/* Asked, never assumed: the same address does not prove the same person. */}
        {suggested && suggested.id !== personId ? (
          <Alert
            className={styles.note}
            type="info"
            message={
              <Trans
                i18nKey={suggested.roleName ? 'users.samePersonRole' : 'users.samePerson'}
                values={{ name: suggested.name, role: suggested.roleName }}
                components={{ b: <strong /> }}
              />
            }
            action={
              <Button size="small" onClick={() => setPersonId(suggested.id)}>
                {t('users.link')}
              </Button>
            }
          />
        ) : null}
      </div>

      <div className={styles.block}>
        <div className={styles.label}>{t('users.level')}</div>
        <LevelField value={level} onChange={setLevel} />
        {level === AppRole.Owner ? <OwnerWarning /> : null}
      </div>

      <div className={styles.block}>
        <div className={styles.label}>
          {t('users.person')} <span className={styles.optional}>{t('users.optional')}</span>
        </div>
        <PersonField value={personId} onChange={setPersonId} people={people} />
      </div>
    </InspectorDrawer>
  );
}

function Refusal({ problem, onOpenMember }: { problem: Problem; onOpenMember: (id: string) => void }) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  if (problem.code !== ProblemCode.MembershipExists)
    return <Alert className={styles.note} type="error" showIcon message={t('users.addressRefused')} />;

  const { membershipId, pending, name } = problem.args;
  return (
    <Alert
      className={styles.note}
      type="info"
      showIcon
      message={pending ? t('users.alreadyInvited') : t('users.alreadyUser')}
      action={
        <Button size="small" onClick={() => onOpenMember(String(membershipId))}>
          {pending ? t('users.openInvite') : t('users.openUser', { name: String(name) })}
        </Button>
      }
    />
  );
}
