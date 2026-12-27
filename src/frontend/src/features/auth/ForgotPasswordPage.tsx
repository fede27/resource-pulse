import { useState } from 'react';
import { Alert, Button, Form, Input, Result, Typography } from 'antd';
import { useTranslation } from 'react-i18next';

import { loginForgotPassword } from '@/api/generated/login/login';
import { LoginLayout } from './LoginLayout';
import { loginErrorMessage } from './loginError';
import { useStyles } from './LoginPage.styles';

/**
 * "Forgot your password?" — asks for the login name and always says the same thing.
 *
 * The server answers before it has looked the account up, so there is nothing to
 * show but "if it exists, we wrote to it". Any friendlier sentence ("no such user",
 * "you sign in with Google") would tell a stranger who has an account here.
 */
export function ForgotPasswordPage() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const [sent, setSent] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const submit = async (loginName: string) => {
    setSubmitting(true);
    setError(null);
    try {
      await loginForgotPassword({ loginName });
      setSent(true);
    } catch (e) {
      setError(loginErrorMessage(t, e));
    } finally {
      setSubmitting(false);
    }
  };

  const noMailAccess = (
    <>
      {t('auth.forgot.noMailAccess')}{' '}
      <Typography.Link href="/login/help">{t('auth.login.contactAdmin')}</Typography.Link>
    </>
  );

  if (sent) {
    return (
      <LoginLayout footer={noMailAccess}>
        <Result
          status="info"
          title={t('auth.forgot.sentTitle')}
          subTitle={t('auth.forgot.sentBody')}
          extra={
            <Button type="primary" href="/login">
              {t('auth.login.backToLogin')}
            </Button>
          }
        />
      </LoginLayout>
    );
  }

  return (
    <LoginLayout footer={noMailAccess}>
      <div className={styles.title}>{t('auth.forgot.title')}</div>
      <div className={styles.subtitle}>{t('auth.forgot.subtitle')}</div>
      {error ? <Alert className={styles.alert} type="error" showIcon message={error} /> : null}

      <Form<{ loginName: string }>
        layout="vertical"
        requiredMark={false}
        onFinish={(v) => void submit(v.loginName)}
      >
        <Form.Item
          name="loginName"
          label={t('auth.login.loginNameLabel')}
          extra={t('auth.forgot.loginNameHint')}
          rules={[{ required: true, whitespace: true, message: t('auth.login.loginNameRequired') }]}
        >
          <Input
            size="large"
            autoComplete="username"
            autoFocus
            placeholder={t('auth.login.loginNamePlaceholder')}
          />
        </Form.Item>
        <Button type="primary" htmlType="submit" block size="large" loading={submitting}>
          {t('auth.forgot.submit')}
        </Button>
      </Form>

      <div className={styles.secondaryAction}>
        <Typography.Link href="/login">{t('auth.login.backToLogin')}</Typography.Link>
      </div>
    </LoginLayout>
  );
}
