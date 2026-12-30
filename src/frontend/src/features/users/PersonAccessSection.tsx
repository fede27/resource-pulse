import { useState } from 'react';
import { Button } from 'antd';
import { useNavigate } from '@tanstack/react-router';
import { useTranslation } from 'react-i18next';

import type { ResourceReadDto } from '@/api/generated/schemas';
import { useAccess } from '@/auth/access';
import { levelName } from '@/auth/levels';
import { InvitePanel } from './InvitePanel';
import { useMembers } from './useMembers';
import { memberName } from './usersModel';
import { useStyles } from './Users.styles';

/** Whether a planned person can enter TimeSloth, inside their panel. Owners only. */
export function PersonAccessSection({
  person,
  className,
}: {
  person: ResourceReadDto;
  className?: string | undefined;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const navigate = useNavigate();
  const isOwner = useAccess().can('administer');
  const { members, seats, isLoading, error } = useMembers(isOwner);
  const [inviting, setInviting] = useState(false);

  if (!isOwner || isLoading || error || !person.id) return null;

  const openMember = (id: string) => void navigate({ to: '/users', search: { user: id } });
  const linked = members.find((m) => m.resourceId === person.id);
  // The same address, not linked: inviting it again would only be refused.
  const sameAddress = person.email
    ? members.find((m) => !m.resourceId && m.email?.toLowerCase() === person.email?.toLowerCase())
    : undefined;
  const member = linked ?? sameAddress;

  return (
    <div>
      <div className={className}>{t('users.accessSection')}</div>
      {member ? (
        <div className={styles.addressRow}>
          <span>
            {!linked
              ? t('users.sameAddressMember')
              : member.isPending
                ? t('users.linkedInvite', { level: levelName(t, member.role) })
                : t('users.linkedUser', { level: levelName(t, member.role) })}
          </span>
          <Button size="small" onClick={() => openMember(member.id)}>
            {member.isPending ? t('users.openInvite') : t('users.openUser', { name: memberName(member) })}
          </Button>
        </div>
      ) : (
        <div className={styles.addressRow}>
          <span>{seats.free === 0 ? t('users.cannotEnterFull') : t('users.cannotEnter')}</span>
          <Button size="small" disabled={seats.free === 0} onClick={() => setInviting(true)}>
            {t('users.inviteToApp')}
          </Button>
        </div>
      )}
      <div className={styles.hint}>{t('users.sectionOwnersOnly')}</div>

      <InvitePanel
        open={inviting}
        onClose={() => setInviting(false)}
        onOpenMember={openMember}
        person={{ id: person.id, email: person.email ?? null }}
      />
    </div>
  );
}
