import { useEffect, useState } from 'react';
import { Alert, Button, Result, Spin, Typography } from 'antd';
import { Trans, useTranslation } from 'react-i18next';

import { loginOpenInvitation, useLoginGetSignInOptions } from '@/api/generated/login/login';
import { ProblemCode, type InvitationDto } from '@/api/generated/schemas';
import { isOidcConfigured, startSignInRedirect } from '@/auth/config';
import { levelAbility } from '@/auth/levels';
import { problemOf, type Problem } from '@/lib/problems';
import { announceWelcome, rememberInvitation } from './invitationSession';
import { LoginLayout } from './LoginLayout';
import { loginErrorMessage } from './loginError';
import { GoogleButton } from './SsoButtons';
import { navigation } from './useLogin';
import { useStyles } from './LoginPage.styles';

type State =
  | { step: 'opening' }
  | { step: 'open'; invitation: InvitationDto }
  | { step: 'refused'; problem: Problem | null; message: string };

/**
 * Where the invitation mail lands: `/login/invite#{token}` (ADR-0042).
 *
 * The token is in the fragment so that it reaches no server log and no referrer. This
 * page only shows the invitation and takes the choice; the sign-in page does the rest,
 * because creating an account needs an authorization request.
 */
export function InvitationPage() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const [token] = useState(() => window.location.hash.slice(1));
  const [state, setState] = useState<State>({ step: 'opening' });

  useEffect(() => {
    // FakeAuth, the development default, has nobody to create an account with.
    if (!isOidcConfigured) {
      navigation.replace('/');
      return;
    }
    let left = false;
    loginOpenInvitation({ token })
      .then((invitation) => !left && setState({ step: 'open', invitation }))
      .catch(
        (e: unknown) =>
          !left && setState({ step: 'refused', problem: problemOf(e), message: loginErrorMessage(t, e) }),
      );
    return () => {
      left = true;
    };
  }, [token, t]);

  if (state.step === 'opening')
    return (
      <LoginLayout>
        <div className={styles.waiting} role="status">
          <Spin />
          <span>{t('auth.invitation.opening')}</span>
        </div>
      </LoginLayout>
    );

  if (state.step === 'refused') return <RefusedInvitation problem={state.problem} message={state.message} />;

  return <OpenInvitation token={token} invitation={state.invitation} />;
}

function OpenInvitation({ token, invitation }: { token: string; invitation: InvitationDto }) {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const { data: options, isPending } = useLoginGetSignInOptions({ query: { staleTime: Infinity } });
  const [leaving, setLeaving] = useState(false);
  const organization = invitation.organization ?? '';

  // Back from the identity provider may restore this page as it was left.
  useEffect(() => {
    const onShow = (e: PageTransitionEvent) => e.persisted && setLeaving(false);
    window.addEventListener('pageshow', onShow);
    return () => window.removeEventListener('pageshow', onShow);
  }, []);

  const choose = (choice: 'google' | 'password') => {
    setLeaving(true);
    rememberInvitation(token, invitation, choice);
    startSignInRedirect('/');
  };

  return (
    <LoginLayout>
      <div className={styles.title}>{t('auth.invitation.title', { organization })}</div>
      <div className={styles.subtitle}>
        {t('auth.invitation.youCan', { ability: levelAbility(t, invitation.role) })}{' '}
        <Trans
          i18nKey="auth.invitation.withAddress"
          values={{ email: invitation.email ?? '' }}
          components={{ b: <strong /> }}
        />
      </div>

      {invitation.hasAccount ? (
        <>
          <Alert
            className={styles.alert}
            type="info"
            showIcon
            message={t('auth.invitation.hasAccountTitle')}
            description={t('auth.invitation.hasAccountBody')}
          />
          <Button
            type="primary"
            block
            size="large"
            href="/login"
            onClick={() => announceWelcome({ organization, level: invitation.role })}
          >
            {t('auth.invitation.goToSignIn')}
          </Button>
        </>
      ) : isPending ? (
        <div className={styles.waiting}>
          <Spin />
        </div>
      ) : (
        <div className={styles.ssoStack}>
          {options?.google ? <GoogleButton disabled={leaving} onClick={() => choose('google')} /> : null}
          <Button
            type={options?.google ? 'default' : 'primary'}
            block
            size="large"
            disabled={leaving}
            onClick={() => choose('password')}
          >
            {t('auth.invitation.choosePassword')}
          </Button>
        </div>
      )}
    </LoginLayout>
  );
}

function RefusedInvitation({ problem, message }: { problem: Problem | null; message: string }) {
  const { t } = useTranslation();
  const { data: options } = useLoginGetSignInOptions({ query: { staleTime: Infinity } });
  const organization = String(problem?.args.organization ?? '');
  const email = String(problem?.args.email ?? '');

  const signIn = (
    <Button type="primary" href="/login">
      {t('auth.invitation.goToSignIn')}
    </Button>
  );

  switch (problem?.code) {
    case ProblemCode.InvitationLinkUsed:
      return (
        <LoginLayout>
          <Result
            status="success"
            title={t('auth.invitation.usedTitle')}
            subTitle={t('auth.invitation.usedBody')}
            extra={signIn}
          />
        </LoginLayout>
      );
    case ProblemCode.InvitationLinkExpired:
      return (
        <LoginLayout>
          <Result
            status="warning"
            title={t('auth.invitation.expiredTitle')}
            subTitle={
              <>
                {t('auth.invitation.expiredBody', { organization })}
                {/* The invite is claimed by the address, not by the link. */}
                {options?.google ? <div>{t('auth.invitation.expiredGoogle', { email })}</div> : null}
              </>
            }
            extra={options?.google ? signIn : undefined}
          />
        </LoginLayout>
      );
    case ProblemCode.InvitationLinkInvalid:
      return (
        <LoginLayout>
          <Result
            status="warning"
            title={t('auth.invitation.invalidTitle')}
            subTitle={t('auth.invitation.invalidBody')}
          />
        </LoginLayout>
      );
    default:
      return (
        <LoginLayout>
          <Result
            status="error"
            title={t('auth.invitation.failedTitle')}
            subTitle={<Typography.Text type="secondary">{message}</Typography.Text>}
            extra={<Button onClick={() => window.location.reload()}>{t('auth.retry')}</Button>}
          />
        </LoginLayout>
      );
  }
}
