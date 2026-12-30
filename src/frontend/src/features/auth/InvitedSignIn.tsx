import { useEffect, useRef } from 'react';
import { Alert, Button, Form, Input, Spin, Typography } from 'antd';
import { Trans, useTranslation } from 'react-i18next';

import type { AcceptInvitationRequestDto } from '@/api/generated/schemas';
import { ProblemCode } from '@/api/generated/schemas';
import type { Problem } from '@/lib/problems';
import { invitationPath, type AcceptedInvitation } from './invitationSession';
import { NewPasswordForm } from './NewPasswordForm';
import { useStyles } from './LoginPage.styles';

export type InvitedAccount = Pick<AcceptInvitationRequestDto, 'givenName' | 'familyName' | 'password'>;

/**
 * The sign-in page for somebody coming from an invitation, in place of the credentials
 * they do not have yet: Google straight away, or the form that creates their account.
 */
export function InvitedSignIn({
  invitation,
  busy,
  redirecting,
  error,
  problem,
  onGoogle,
  onAccept,
}: {
  invitation: AcceptedInvitation;
  busy: boolean;
  redirecting: boolean;
  error: string | null;
  problem: Problem | null;
  onGoogle: () => Promise<void>;
  onAccept: (account: InvitedAccount) => void;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  // Chosen on the previous page, so no second click here. Once: the ref outlives
  // StrictMode's double effect.
  const started = useRef(false);
  useEffect(() => {
    if (invitation.choice !== 'google' || started.current) return;
    started.current = true;
    void onGoogle();
  }, [invitation.choice, onGoogle]);

  const back = (
    <div className={styles.secondaryAction}>
      <Typography.Link href={invitationPath(invitation.token)}>{t('auth.invitation.back')}</Typography.Link>
    </div>
  );

  if (problem?.code === ProblemCode.InvitationAddressMismatch) {
    const used = String(problem.args.used);
    return (
      <>
        <div className={styles.title}>{t('auth.invitation.mismatchTitle')}</div>
        <p>
          <Trans
            i18nKey="auth.invitation.mismatchBody"
            values={{ email: String(problem.args.invited), used }}
            components={{ b: <strong /> }}
          />
        </p>
        <Button type="primary" block size="large" loading={busy} onClick={() => void onGoogle()}>
          {t('auth.invitation.mismatchRetry')}
        </Button>
        <p className={styles.afterAction}>{t('auth.invitation.mismatchKeep', { used })}</p>
      </>
    );
  }

  if (problem?.code === ProblemCode.InvitationAccountExists)
    return (
      <>
        <div className={styles.title}>{t('auth.invitation.hasAccountTitle')}</div>
        <div className={styles.subtitle}>{t('auth.invitation.hasAccountBody')}</div>
        <Button type="primary" block size="large" href="/login">
          {t('auth.invitation.goToSignIn')}
        </Button>
      </>
    );

  if (invitation.choice !== 'password')
    return !busy ? (
      <>
        {error ? <Alert className={styles.alert} type="error" showIcon message={error} /> : null}
        <Button type="primary" block size="large" loading={busy} onClick={() => void onGoogle()}>
          {t('auth.login.ssoGoogle')}
        </Button>
        {back}
      </>
    ) : (
      <div className={styles.waiting} role="status">
        <Spin />
        <span>{t('auth.invitation.goingToGoogle')}</span>
      </div>
    );

  return (
    <>
      <div className={styles.title}>{t('auth.invitation.formTitle')}</div>
      <div className={styles.subtitle}>
        <Trans
          i18nKey="auth.invitation.formSubtitle"
          values={{ organization: invitation.organization, email: invitation.email }}
          components={{ b: <strong /> }}
        />
      </div>
      {redirecting ? (
        <Alert className={styles.alert} type="success" showIcon message={t('auth.login.redirecting')} />
      ) : null}
      {error ? <Alert className={styles.alert} type="error" showIcon message={error} /> : null}

      <NewPasswordForm<Omit<InvitedAccount, 'password'>>
        submitting={busy}
        submitLabel={t('auth.invitation.submit')}
        passwordLabel={t('auth.login.passwordLabel')}
        account={invitation.email}
        onSubmit={(password, { givenName, familyName }) => onAccept({ givenName, familyName, password })}
      >
        <Form.Item
          name="givenName"
          label={t('auth.invitation.givenName')}
          rules={[
            { required: true, whitespace: true, message: t('auth.invitation.givenNameRequired') },
            { max: 200 },
          ]}
        >
          <Input size="large" autoComplete="given-name" autoFocus />
        </Form.Item>
        <Form.Item
          name="familyName"
          label={t('auth.invitation.familyName')}
          rules={[
            { required: true, whitespace: true, message: t('auth.invitation.familyNameRequired') },
            { max: 200 },
          ]}
        >
          <Input size="large" autoComplete="family-name" />
        </Form.Item>
      </NewPasswordForm>
      {back}
    </>
  );
}
