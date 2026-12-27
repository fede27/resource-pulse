import { Button, Result } from 'antd';
import { useTranslation } from 'react-i18next';

import { LoginLayout } from './LoginLayout';

/**
 * "Contact your administrator" — for whoever the self-service paths cannot help:
 * no account yet, or no access to the mailbox the reset link goes to.
 *
 * It carries no address: before sign-in there is no tenant, so the page cannot
 * know whose administrator it would be naming.
 */
export function LoginHelpPage() {
  const { t } = useTranslation();

  return (
    <LoginLayout>
      <Result
        status="info"
        title={t('auth.help.title')}
        subTitle={t('auth.help.body')}
        extra={
          <Button type="primary" href="/login">
            {t('auth.login.backToLogin')}
          </Button>
        }
      />
    </LoginLayout>
  );
}
