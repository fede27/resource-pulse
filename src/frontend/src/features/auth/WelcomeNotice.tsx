import { useState } from 'react';
import { Alert, Button, Space } from 'antd';
import { useNavigate } from '@tanstack/react-router';
import { Trans, useTranslation } from 'react-i18next';

import { useMeGet } from '@/api/generated/me/me';
import { levelAbility } from '@/auth/levels';
import { forgetWelcome, readWelcome } from './invitationSession';
import { useStyles } from './WelcomeNotice.styles';

/** Says once, inside, that the invitation worked. Until it is dismissed, or the tab closed. */
export function WelcomeNotice() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const navigate = useNavigate();
  const { data: me } = useMeGet();
  const [welcome, setWelcome] = useState(readWelcome);

  if (!welcome) return null;

  const dismiss = () => {
    forgetWelcome();
    setWelcome(null);
  };

  return (
    <Alert
      className={styles.root}
      type="success"
      showIcon
      message={
        <Trans
          i18nKey={me?.name ? 'auth.invitation.welcomeName' : 'auth.invitation.welcome'}
          values={{ name: me?.name, organization: welcome.organization }}
          components={{ b: <strong /> }}
        />
      }
      description={t('auth.invitation.welcomeCan', { ability: levelAbility(t, welcome.level) })}
      action={
        <Space>
          <Button size="small" onClick={dismiss}>
            {t('auth.invitation.understood')}
          </Button>
          <Button
            size="small"
            type="primary"
            onClick={() => {
              dismiss();
              void navigate({ to: '/projects' });
            }}
          >
            {t('auth.invitation.goToProjects')}
          </Button>
        </Space>
      }
    />
  );
}
