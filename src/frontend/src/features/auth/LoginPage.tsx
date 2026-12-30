import { useEffect, useState } from 'react';
import { Alert, Button, Form, Input, Result, Spin, Typography } from 'antd';
import { useTranslation } from 'react-i18next';

import { isOidcConfigured, startSignInRedirect } from '@/auth/config';
import { InvitedSignIn } from './InvitedSignIn';
import { forgetInvitation, invitationPath, readInvitation } from './invitationSession';
import { LoginLayout } from './LoginLayout';
import { NewPasswordForm } from './NewPasswordForm';
import { SsoButtons } from './SsoButtons';
import { navigation, readGoogleReturn, useLogin } from './useLogin';
import { useStyles } from './LoginPage.styles';

/** Zitadel appends this when it hands an authorization request to our page. */
const AUTH_REQUEST_PARAM = 'authRequest';

type CredentialsForm = { loginName: string; password: string };

/**
 * Our own sign-in screen (ADR-0031), replacing Zitadel's hosted login.
 *
 * It lives OUTSIDE the app shell and outside `AccessGate`: the caller has no
 * token yet, so there is no tenant, no membership and nothing to gate. What it
 * produces is a callback URL; everything after that — code exchange, PKCE, tenant
 * resolution, membership — is the flow that already existed (ADR-0029/0030).
 */
export function LoginPage() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const authRequestId = useAuthRequestId();
  // Read once: the hook takes the token out of the address right after.
  const [googleReturn] = useState(() => readGoogleReturn(window.location.search));
  // Only for the authorization request its page asked for: whoever opens /login on their
  // own is signing in, not accepting an invitation left behind in this tab.
  const [invitation] = useState(() => (authRequestId ? readInvitation() : null));
  const {
    phase,
    error,
    problem,
    submitting,
    redirecting,
    email,
    submitCredentials,
    submitNewPassword,
    startGoogle,
    linkGoogle,
    acceptInvitation,
  } = useLogin(authRequestId, googleReturn, invitation);

  // Two ways to arrive here without an authorization request: a bookmark, or a
  // reload after the id has been spent. Neither can complete a sign-in, so bounce
  // through the identity provider, which creates one and sends the browser back
  // with it. Self-healing, and the deep link the user was after still survives the
  // round trip because `signinRedirect` carries it in `state`.
  useEffect(() => {
    if (!isOidcConfigured) {
      // FakeAuth is the default development provider: there is no identity
      // provider to sign in against and no login page to show.
      navigation.replace('/');
      return;
    }
    if (!authRequestId) {
      forgetInvitation();
      startSignInRedirect('/');
    }
  }, [authRequestId]);

  if (!isOidcConfigured || !authRequestId) {
    return (
      <LoginLayout>
        <Typography.Text type="secondary">{t('auth.signingIn')}</Typography.Text>
      </LoginLayout>
    );
  }

  // Coming from an invitation there are no credentials to ask for.
  if (invitation && phase === 'credentials')
    return (
      <LoginLayout>
        <InvitedSignIn
          invitation={invitation}
          busy={submitting || redirecting}
          redirecting={redirecting}
          error={error}
          problem={problem}
          onGoogle={startGoogle}
          onAccept={(account) => void acceptInvitation(account)}
        />
      </LoginLayout>
    );

  return (
    <LoginLayout
      footer={
        <>
          {/* Not while linking: that screen has just said the account exists. */}
          {phase === 'googleLink' ? null : <>{t('auth.login.noAccount')} </>}
          {/* Plain anchors, not <Link>: this screen sits outside the app shell on
              purpose, and there is no state worth preserving between two static
              pages. A router dependency would only tie the sign-in screen to the
              thing it deliberately renders before. */}
          <Typography.Link href="/login/help">{t('auth.login.contactAdmin')}</Typography.Link>
        </>
      }
    >
      {phase === 'additionalFactor' ? (
        <Result
          status="info"
          title={t('auth.login.additionalFactorTitle')}
          subTitle={t('auth.login.additionalFactorBody')}
        />
      ) : phase === 'expired' ? (
        <Result
          status="warning"
          title={t('auth.login.expiredTitle')}
          subTitle={error}
          extra={
            // Without an id, /login asks the identity provider for a fresh one.
            <Button type="primary" href={invitation ? invitationPath(invitation.token) : '/login'}>
              {t('auth.login.startAgain')}
            </Button>
          }
        />
      ) : phase === 'googleReturn' && !redirecting ? (
        <div className={styles.waiting} role="status">
          <Spin />
          <span>{t('auth.login.googleCompleting')}</span>
        </div>
      ) : (
        <>
          <div className={styles.title}>
            {phase === 'passwordChange'
              ? t('auth.login.changeTitle')
              : phase === 'googleLink'
                ? t('auth.login.linkTitle')
                : t('auth.login.title')}
          </div>
          <div className={styles.subtitle}>
            {phase === 'passwordChange'
              ? t('auth.login.changeSubtitle')
              : phase === 'googleLink'
                ? t('auth.login.linkSubtitle', { email: email ?? '' })
                : t('auth.login.subtitle')}
          </div>

          {redirecting ? (
            <Alert
              className={styles.alert}
              type="success"
              showIcon
              message={t('auth.login.redirecting')}
            />
          ) : null}
          {error ? (
            <Alert className={styles.alert} type="error" showIcon message={error} />
          ) : null}

          {phase === 'passwordChange' ? (
            <NewPasswordForm
              submitting={submitting || redirecting}
              submitLabel={t('auth.login.changeSubmit')}
              onSubmit={(password) => void submitNewPassword(password)}
            />
          ) : phase === 'googleLink' ? (
            <LinkGoogleForm
              submitting={submitting || redirecting}
              onSubmit={(password) => void linkGoogle(password)}
            />
          ) : phase === 'googleReturn' ? null : (
            <CredentialsForm
              submitting={submitting || redirecting}
              onSubmit={(v) => void submitCredentials(v.loginName, v.password)}
            />
          )}
        </>
      )}

      {/* Federated sign-in belongs to the credentials step only: mid-flow it
          would abandon a password the user has already proved. */}
      {phase === 'credentials' ? (
        <SsoButtons disabled={submitting || redirecting} onGoogle={() => void startGoogle()} />
      ) : null}
    </LoginLayout>
  );
}

function CredentialsForm({
  submitting,
  onSubmit,
}: {
  submitting: boolean;
  onSubmit: (values: CredentialsForm) => void;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  return (
    <Form<CredentialsForm> layout="vertical" onFinish={onSubmit} requiredMark={false}>
      <Form.Item
        name="loginName"
        label={t('auth.login.loginNameLabel')}
        rules={[{ required: true, message: t('auth.login.loginNameRequired') }]}
      >
        <Input
          size="large"
          autoComplete="username"
          autoFocus
          placeholder={t('auth.login.loginNamePlaceholder')}
        />
      </Form.Item>

      <Form.Item
        name="password"
        label={t('auth.login.passwordLabel')}
        rules={[{ required: true, message: t('auth.login.passwordRequired') }]}
      >
        <Input.Password
          size="large"
          autoComplete="current-password"
          placeholder={t('auth.login.passwordPlaceholder')}
        />
      </Form.Item>

      {/* On its own row, as in the mockup — and deliberately NOT inside the
          label: nesting a link there makes the field's accessible name read
          "Password Password dimenticata?". */}
      <div className={styles.forgotRow}>
        <Typography.Link href="/login/forgot">{t('auth.login.forgotPassword')}</Typography.Link>
      </div>

      <Button type="primary" htmlType="submit" block size="large" loading={submitting}>
        {submitting ? t('auth.login.submitting') : t('auth.login.submit')}
      </Button>
    </Form>
  );
}

/**
 * An account with this address already exists: its password, once, is what allows
 * linking Google to it. The address alone never does (ADR-0031).
 */
function LinkGoogleForm({
  submitting,
  onSubmit,
}: {
  submitting: boolean;
  onSubmit: (password: string) => void;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  return (
    <Form<{ password: string }>
      layout="vertical"
      onFinish={(v) => onSubmit(v.password)}
      requiredMark={false}
    >
      <Form.Item
        name="password"
        label={t('auth.login.passwordLabel')}
        rules={[{ required: true, message: t('auth.login.passwordRequired') }]}
      >
        <Input.Password
          size="large"
          autoComplete="current-password"
          autoFocus
          placeholder={t('auth.login.passwordPlaceholder')}
        />
      </Form.Item>
      <div className={styles.forgotRow}>
        <Typography.Link href="/login/forgot">{t('auth.login.forgotPassword')}</Typography.Link>
      </div>
      <Button type="primary" htmlType="submit" block size="large" loading={submitting}>
        {t('auth.login.linkSubmit')}
      </Button>
      <div className={styles.secondaryAction}>
        <Typography.Link href="/login">{t('auth.login.backToLogin')}</Typography.Link>
      </div>
    </Form>
  );
}

/** The authorization request id from the query string, read once per render. */
function useAuthRequestId(): string | null {
  const [id] = useState(() => new URLSearchParams(window.location.search).get(AUTH_REQUEST_PARAM));
  return id;
}
