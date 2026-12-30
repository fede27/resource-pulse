/* eslint-disable no-restricted-syntax --
 * The only sanctioned hex outside src/app/palette.ts. This is Google's
 * registered brand mark: its colours are fixed by Google's brand guidelines, are
 * not part of our design language, and must NOT be derived from our palette or
 * re-themed. Deriving them would be both wrong and a trademark problem.
 */
import { Button, Divider } from 'antd';
import { useTranslation } from 'react-i18next';

import { useLoginGetSignInOptions } from '@/api/generated/login/login';
import { useStyles } from './LoginPage.styles';

function GoogleMark() {
  return (
    <svg width="18" height="18" viewBox="0 0 48 48" aria-hidden focusable="false">
      <path
        fill="#FFC107"
        d="M43.6 20.5H42V20H24v8h11.3C33.7 32.7 29.3 36 24 36c-6.6 0-12-5.4-12-12s5.4-12 12-12c3.1 0 5.9 1.1 8 3l5.7-5.7C34.6 6.1 29.6 4 24 4 12.9 4 4 12.9 4 24s8.9 20 20 20 20-8.9 20-20c0-1.3-.1-2.7-.4-3.5z"
      />
      <path
        fill="#FF3D00"
        d="M6.3 14.7l6.6 4.8C14.6 15.9 18.9 13 24 13c3.1 0 5.9 1.1 8 3l5.7-5.7C34.6 6.1 29.6 4 24 4 16.3 4 9.7 8.3 6.3 14.7z"
      />
      <path
        fill="#4CAF50"
        d="M24 44c5.5 0 10.4-1.9 14.2-5.1l-6.6-5.4C29.5 35.4 26.9 36 24 36c-5.3 0-9.7-3.3-11.3-8l-6.6 5.1C9.6 39.6 16.3 44 24 44z"
      />
      <path
        fill="#1976D2"
        d="M43.6 20.5H42V20H24v8h11.3c-.8 2.3-2.3 4.3-4.2 5.6l6.6 5.4C41.5 36.3 44 30.7 44 24c0-1.3-.1-2.7-.4-3.5z"
      />
    </svg>
  );
}

export function GoogleButton({ disabled, onClick }: { disabled: boolean; onClick: () => void }) {
  const { t } = useTranslation();
  return (
    <Button block size="large" icon={<GoogleMark />} disabled={disabled} onClick={onClick}>
      {t('auth.login.ssoGoogle')}
    </Button>
  );
}

/**
 * Federated sign-in (ADR-0031): Google, and only where it is configured.
 *
 * The server says whether it is — the page never learns the provider's id. While
 * the answer is unknown, or if it cannot be had, nothing is shown: the password
 * form works on its own, and a button that may lead nowhere is not worth drawing.
 */
export function SsoButtons({ disabled, onGoogle }: { disabled: boolean; onGoogle: () => void }) {
  const { t } = useTranslation();
  const { styles } = useStyles();
  const { data } = useLoginGetSignInOptions({ query: { staleTime: Infinity } });

  if (!data?.google) return null;

  return (
    <>
      <Divider className={styles.divider} plain>
        {t('auth.login.ssoDivider')}
      </Divider>
      <div className={styles.ssoStack}>
        <GoogleButton disabled={disabled} onClick={onGoogle} />
      </div>
    </>
  );
}
