import { useState } from 'react';
import { Alert, Button, Result } from 'antd';
import { useTranslation } from 'react-i18next';

import { loginResetPassword } from '@/api/generated/login/login';
import { ProblemCode } from '@/api/generated/schemas';
import { problemOf } from '@/lib/problems';
import { LoginLayout } from './LoginLayout';
import { loginErrorMessage } from './loginError';
import { NewPasswordForm } from './NewPasswordForm';
import { useStyles } from './LoginPage.styles';

/**
 * Where the reset mail lands: `/login/reset?userId=…&code=…`.
 *
 * It signs nobody in. The authorization request the user started from is long
 * spent, so success leads back to `/login`, which asks the identity provider for a
 * fresh one exactly as it does for a bookmark.
 */
export function ResetPasswordPage() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const [link] = useState(() => {
    const query = new URLSearchParams(window.location.search);
    return { userId: query.get('userId'), code: query.get('code') };
  });
  const [outcome, setOutcome] = useState<'form' | 'done' | 'deadLink'>(
    link.userId && link.code ? 'form' : 'deadLink',
  );
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const submit = async (newPassword: string) => {
    if (!link.userId || !link.code) return;
    setSubmitting(true);
    setError(null);
    try {
      await loginResetPassword({ userId: link.userId, code: link.code, newPassword });
      setOutcome('done');
    } catch (e) {
      // A dead link replaces the form: no password typed here can succeed any more.
      // A refused password keeps it, because the code is still good.
      if (problemOf(e)?.code === ProblemCode.PasswordResetLinkInvalid) setOutcome('deadLink');
      else setError(loginErrorMessage(t, e));
    } finally {
      setSubmitting(false);
    }
  };

  if (outcome === 'done') {
    return (
      <LoginLayout>
        <Result
          status="success"
          title={t('auth.reset.doneTitle')}
          subTitle={t('auth.reset.doneBody')}
          extra={
            <Button type="primary" href="/login">
              {t('auth.login.submit')}
            </Button>
          }
        />
      </LoginLayout>
    );
  }

  if (outcome === 'deadLink') {
    return (
      <LoginLayout>
        <Result
          status="warning"
          title={t('auth.reset.deadLinkTitle')}
          subTitle={t('problems.codes.password-reset-link-invalid')}
          extra={
            <Button type="primary" href="/login/forgot">
              {t('auth.reset.requestNew')}
            </Button>
          }
        />
      </LoginLayout>
    );
  }

  return (
    <LoginLayout>
      <div className={styles.title}>{t('auth.reset.title')}</div>
      <div className={styles.subtitle}>{t('auth.reset.subtitle')}</div>
      {error ? <Alert className={styles.alert} type="error" showIcon message={error} /> : null}
      <NewPasswordForm
        submitting={submitting}
        submitLabel={t('auth.reset.submit')}
        onSubmit={(password) => void submit(password)}
      />
    </LoginLayout>
  );
}
