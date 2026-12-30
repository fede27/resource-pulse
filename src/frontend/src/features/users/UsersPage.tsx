import { useMemo, useState } from 'react';
import { Alert, Button, Input, Result, Skeleton, Table, Tag } from 'antd';
import { SearchOutlined, UserAddOutlined } from '@ant-design/icons';
import type { ColumnsType } from 'antd/es/table';
import { Trans, useTranslation } from 'react-i18next';

import { useAccess } from '@/auth/access';
import { levelName } from '@/auth/levels';
import { InitialsAvatar } from '@/components/domain/InitialsAvatar';
import { PageHeader } from '@/components/domain/PageHeader';
import { SignalCards, type SignalItem } from '@/components/domain/SignalCards';
import { InvitePanel } from './InvitePanel';
import { MailState } from './MailState';
import { UserInspector } from './UserInspector';
import { useMembers, usePeople } from './useMembers';
import {
  filterMembers,
  hasMailFailed,
  invitedOn,
  memberName,
  SEARCH_FROM,
  type Member,
  type Seats,
} from './usersModel';
import { useStyles } from './Users.styles';

export type UsersPageProps = {
  /** The user whose panel is open: it lives in the address, so it can be linked to. */
  openId: string | null;
  onOpen: (id: string | null) => void;
};

/** Who can enter the organization, and at what level (ADR-0030, ADR-0042). */
export function UsersPage(props: UsersPageProps) {
  const { t } = useTranslation();
  // The server refuses everybody else: this only spares them an error.
  if (!useAccess().can('administer')) return <Result status="403" subTitle={t('users.ownersOnly')} />;
  return <Users {...props} />;
}

function Users({ openId, onOpen }: UsersPageProps) {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const { members, seats, isLoading, error, retry, refresh } = useMembers();
  const people = usePeople();
  const [query, setQuery] = useState('');
  const [inviting, setInviting] = useState(false);

  const searchable = members.length >= SEARCH_FROM;
  const shown = useMemo(
    () => (searchable ? filterMembers(members, query) : members),
    [members, query, searchable],
  );
  const pending = shown.filter((m) => m.isPending);
  const active = shown.filter((m) => !m.isPending);
  const waiting = members.filter((m) => m.isPending).length;
  const failed = members.filter(hasMailFailed).length;
  const opened = members.find((m) => m.id === openId) ?? null;

  const signals: SignalItem[] = [
    {
      key: 'seats',
      label: t('users.cards.seats'),
      value: t('users.cards.seatsValue', { used: seats.used, max: seats.max }),
      tone: seats.free === 0 ? 'warning' : 'neutral',
    },
    ...(waiting > 0
      ? [{ key: 'waiting', label: t('users.cards.waiting'), value: waiting, tone: 'neutral' as const }]
      : []),
    ...(failed > 0
      ? [{ key: 'failed', label: t('users.cards.failed'), value: failed, tone: 'danger' as const }]
      : []),
  ];

  const invite = (
    <Button
      type="primary"
      icon={<UserAddOutlined />}
      disabled={seats.free === 0}
      onClick={() => {
        onOpen(null);
        setInviting(true);
      }}
    >
      {t('users.invite')}
    </Button>
  );

  return (
    <div>
      <PageHeader
        title={t('users.title')}
        subtitle={t('users.subtitle')}
        signals={isLoading || error ? undefined : <SignalCards items={signals} />}
        actions={isLoading || error ? undefined : invite}
      />

      {isLoading ? (
        <Skeleton active />
      ) : error ? (
        <Alert
          type="error"
          showIcon
          message={t('users.errorTitle')}
          description={t('users.errorBody')}
          action={<Button onClick={() => void retry()}>{t('users.retry')}</Button>}
        />
      ) : (
        <>
          <SeatsBanner seats={seats} alone={members.length === 1} />

          {searchable && (
            <Input
              className={styles.search}
              allowClear
              prefix={<SearchOutlined />}
              placeholder={t('users.search')}
              aria-label={t('users.search')}
              value={query}
              onChange={(e) => setQuery(e.target.value)}
            />
          )}

          {shown.length === 0 ? (
            <div className={styles.noResults}>{t('users.noResults', { text: query.trim() })}</div>
          ) : null}

          {pending.length > 0 && (
            <MemberTable
              title={t('users.pending')}
              count={
                pending.length === 1
                  ? t('users.pendingCountSingle')
                  : t('users.pendingCountMany', { n: pending.length })
              }
              members={pending}
              withMail
              onOpen={onOpen}
            />
          )}
          {active.length > 0 && (
            <MemberTable
              title={t('users.active')}
              count={
                active.length === 1
                  ? t('users.activeCountSingle')
                  : t('users.activeCountMany', { n: active.length })
              }
              members={active}
              onOpen={onOpen}
            />
          )}
        </>
      )}

      <UserInspector
        member={opened}
        members={members}
        people={people}
        onClose={() => onOpen(null)}
        refresh={refresh}
      />
      <InvitePanel
        open={inviting}
        onClose={() => setInviting(false)}
        onOpenMember={(id) => {
          setInviting(false);
          onOpen(id);
        }}
      />
    </div>
  );
}

function SeatsBanner({ seats, alone }: { seats: Seats; alone: boolean }) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  if (seats.used > seats.max)
    return (
      <Alert
        className={styles.banner}
        type="warning"
        showIcon
        message={
          <Trans
            i18nKey="users.overLimit"
            values={{ used: seats.used, max: seats.max, toFree: seats.used - seats.max + 1 }}
            components={{ b: <strong /> }}
          />
        }
      />
    );
  if (seats.free === 0)
    return (
      <Alert
        className={styles.banner}
        type="info"
        showIcon
        message={
          <Trans
            i18nKey={seats.max === 1 ? 'users.fullSingle' : 'users.full'}
            values={{ max: seats.max }}
            components={{ b: <strong /> }}
          />
        }
      />
    );
  if (alone)
    return (
      <Alert
        className={styles.banner}
        type="info"
        showIcon
        message={
          seats.free === 1 ? t('users.aloneSingle') : t('users.aloneMany', { n: seats.free })
        }
      />
    );
  return null;
}

function MemberTable({
  title,
  count,
  members,
  withMail = false,
  onOpen,
}: {
  title: string;
  count: string;
  members: Member[];
  withMail?: boolean;
  onOpen: (id: string) => void;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  const columns: ColumnsType<Member> = [
    {
      key: 'who',
      title: withMail ? t('users.columns.invite') : t('users.columns.user'),
      ellipsis: true,
      render: (_, m) => (
        <div className={styles.who}>
          {m.isPending ? null : <InitialsAvatar name={memberName(m)} size={32} seed={m.id} />}
          <div className={styles.whoText}>
            <button type="button" className={styles.rowButton}>
              {memberName(m)}
            </button>
            <div className={styles.secondary}>
              {m.isPending ? t('users.invitedOn', { date: invitedOn(m) }) : m.displayName ? m.email : null}
            </div>
          </div>
          {m.isSelf ? <Tag>{t('users.you')}</Tag> : null}
        </div>
      ),
    },
    {
      key: 'level',
      title: t('users.columns.level'),
      width: 130,
      render: (_, m) => levelName(t, m.role),
    },
    ...(withMail
      ? [
          {
            key: 'mail',
            title: t('users.columns.mail'),
            width: 190,
            render: (_: unknown, m: Member) => <MailState state={m.invitationMail} />,
          },
        ]
      : []),
    {
      key: 'person',
      title: t('users.columns.person'),
      width: 240,
      ellipsis: true,
      render: (_, m) =>
        m.resourceName ?? <span className={styles.absent}>{t('users.personMissing')}</span>,
    },
  ];

  return (
    <section className={styles.section} aria-label={title}>
      <div className={styles.sectionHead}>
        <span className={styles.sectionTitle}>{title}</span>
        <span className={styles.sectionCount}>{count}</span>
      </div>
      <Table<Member>
        className={styles.table}
        rowKey="id"
        columns={columns}
        dataSource={members}
        pagination={false}
        tableLayout="fixed"
        onRow={(m) => ({ onClick: () => onOpen(m.id) })}
      />
    </section>
  );
}
