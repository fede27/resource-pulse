import { Alert, Radio, Select } from 'antd';
import { useTranslation } from 'react-i18next';

import { AppRole } from '@/api/generated/schemas';
import { LEVELS, levelDescription, levelName } from '@/auth/levels';
import type { LinkablePerson } from './usersModel';
import { useStyles } from './Users.styles';

/** The three levels, each with what it allows. */
export function LevelField({
  value,
  onChange,
  disabled = false,
}: {
  value: AppRole;
  onChange: (level: AppRole) => void;
  disabled?: boolean;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  return (
    <Radio.Group
      aria-label={t('users.level')}
      className={styles.levels}
      value={value}
      disabled={disabled}
      onChange={(e) => onChange(e.target.value as AppRole)}
    >
      {LEVELS.map((level) => (
        <Radio key={level} value={level}>
          <span className={styles.levelName}>{levelName(t, level)}</span>
          <span className={styles.levelText}>{levelDescription(t, level)}</span>
        </Radio>
      ))}
    </Radio.Group>
  );
}

/** Said before an Owner is made, because they can then act on whoever made them. */
export function OwnerWarning() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  return <Alert className={styles.note} type="warning" showIcon message={t('users.becomesOwner')} />;
}

export function PersonField({
  value,
  onChange,
  people,
}: {
  value: string | null;
  onChange: (personId: string | null) => void;
  people: LinkablePerson[];
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  return (
    <>
      <Select<string>
        aria-label={t('users.person')}
        className={styles.fullWidth}
        value={value}
        allowClear
        showSearch
        optionFilterProp="label"
        placeholder={t('users.personNone')}
        onChange={(id: string | undefined) => onChange(id ?? null)}
        options={people.map((p) => ({
          value: p.id,
          label: p.roleName ? `${p.name} · ${p.roleName}` : p.name,
        }))}
      />
      <div className={styles.hint}>{t('users.personHint')}</div>
    </>
  );
}
