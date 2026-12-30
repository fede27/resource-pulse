import type { ReactNode } from 'react';
import { Button, Form, Input } from 'antd';
import { useTranslation } from 'react-i18next';

import { useLoginGetPasswordPolicy } from '@/api/generated/login/login';
import type { PasswordPolicyDto } from '@/api/generated/schemas';
import { useStyles } from './LoginPage.styles';

type PasswordForm = { newPassword: string; confirmPassword: string };

/**
 * Choosing a new password — after a mandatory change, after a reset link, and (with the
 * extra fields as children) when an invitation creates the account.
 *
 * The rules are read from the identity provider and listed, never evaluated here:
 * a green tick the server then contradicts is worse than no tick, and duplicating
 * the policy is how the two drift apart. When a password is refused, the server
 * names the rule.
 */
export function NewPasswordForm<Extra extends object = object>({
  submitting,
  submitLabel,
  passwordLabel,
  account,
  children,
  onSubmit,
}: {
  submitting: boolean;
  submitLabel: string;
  /** For an account that has no old password to tell this one from. */
  passwordLabel?: string;
  /** The address this password is for: a password manager saves it with that name. */
  account?: string;
  /** Fields before the password, whose values go to `onSubmit`. */
  children?: ReactNode;
  onSubmit: (newPassword: string, extra: Extra) => void;
}) {
  const { t } = useTranslation();
  const { styles } = useStyles();

  return (
    <Form<PasswordForm & Extra>
      layout="vertical"
      onFinish={(values) => onSubmit(values.newPassword, values)}
      requiredMark={false}
    >
      {account ? (
        <input
          className={styles.accountField}
          type="email"
          autoComplete="username"
          value={account}
          readOnly
          tabIndex={-1}
          aria-hidden
        />
      ) : null}
      {children}
      <Form.Item
        name="newPassword"
        label={passwordLabel ?? t('auth.login.newPasswordLabel')}
        rules={[{ required: true, message: t('auth.login.newPasswordRequired') }]}
        extra={<PasswordRules />}
      >
        <Input.Password
          size="large"
          autoComplete="new-password"
          autoFocus={!children}
          placeholder={t('auth.login.newPasswordPlaceholder')}
        />
      </Form.Item>

      <Form.Item
        name="confirmPassword"
        label={t('auth.login.confirmPasswordLabel')}
        dependencies={['newPassword']}
        rules={[
          { required: true, message: t('auth.login.newPasswordRequired') },
          ({ getFieldValue }) => ({
            validator: (_, value: string) =>
              !value || value === getFieldValue('newPassword')
                ? Promise.resolve()
                : Promise.reject(new Error(t('auth.login.confirmPasswordMismatch'))),
          }),
        ]}
      >
        <Input.Password size="large" autoComplete="new-password" />
      </Form.Item>

      <Button type="primary" htmlType="submit" block size="large" loading={submitting}>
        {submitLabel}
      </Button>
    </Form>
  );
}

/** The policy as a list. Absent while loading or unreadable: the form works without it. */
function PasswordRules() {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const { data } = useLoginGetPasswordPolicy({ query: { staleTime: Infinity } });

  if (!data) return null;

  const rules = rulesOf(data).map((rule) => {
    switch (rule) {
      case 'length':
        return t('auth.password.ruleLength', { min: data.minLength });
      case 'uppercase':
        return t('auth.password.ruleUppercase');
      case 'lowercase':
        return t('auth.password.ruleLowercase');
      case 'number':
        return t('auth.password.ruleNumber');
      case 'symbol':
        return t('auth.password.ruleSymbol');
    }
  });

  if (rules.length === 0) return null;

  return (
    <div className={styles.passwordRules}>
      {t('auth.password.rulesTitle')}
      <ul>
        {rules.map((rule) => (
          <li key={rule}>{rule}</li>
        ))}
      </ul>
    </div>
  );
}

type Rule = 'length' | 'uppercase' | 'lowercase' | 'number' | 'symbol';

function rulesOf(policy: PasswordPolicyDto): Rule[] {
  const rules: Rule[] = [];
  if (policy.minLength > 0) rules.push('length');
  if (policy.requiresUppercase) rules.push('uppercase');
  if (policy.requiresLowercase) rules.push('lowercase');
  if (policy.requiresNumber) rules.push('number');
  if (policy.requiresSymbol) rules.push('symbol');
  return rules;
}
