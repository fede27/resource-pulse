import { Button, Form, Input } from 'antd';
import { useTranslation } from 'react-i18next';

import { useLoginGetPasswordPolicy } from '@/api/generated/login/login';
import type { PasswordPolicyDto } from '@/api/generated/schemas';
import { useStyles } from './LoginPage.styles';

type PasswordForm = { newPassword: string; confirmPassword: string };

/**
 * Choosing a new password — after a mandatory change, and after a reset link.
 *
 * The rules are read from the identity provider and listed, never evaluated here:
 * a green tick the server then contradicts is worse than no tick, and duplicating
 * the policy is how the two drift apart. When a password is refused, the server
 * names the rule.
 */
export function NewPasswordForm({
  submitting,
  submitLabel,
  onSubmit,
}: {
  submitting: boolean;
  submitLabel: string;
  onSubmit: (newPassword: string) => void;
}) {
  const { t } = useTranslation();

  return (
    <Form<PasswordForm>
      layout="vertical"
      onFinish={(v) => onSubmit(v.newPassword)}
      requiredMark={false}
    >
      <Form.Item
        name="newPassword"
        label={t('auth.login.newPasswordLabel')}
        rules={[{ required: true, message: t('auth.login.newPasswordRequired') }]}
        extra={<PasswordRules />}
      >
        <Input.Password
          size="large"
          autoComplete="new-password"
          autoFocus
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
