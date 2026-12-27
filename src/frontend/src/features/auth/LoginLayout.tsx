import type { ReactNode } from 'react';
import { ClockCircleOutlined } from '@ant-design/icons';
import { useTranslation } from 'react-i18next';

import { useStyles } from './LoginPage.styles';

/**
 * The frame every sign-in screen shares: brand mark, card, optional footer.
 * These screens render OUTSIDE the app shell — there is no session yet, so there
 * is no navigation to draw.
 */
export function LoginLayout({ children, footer }: { children: ReactNode; footer?: ReactNode }) {
  const { styles } = useStyles();

  return (
    <div className={styles.page}>
      <div className={styles.column}>
        <Brand />
        <div className={styles.card}>{children}</div>
        {footer ? <div className={styles.footer}>{footer}</div> : null}
      </div>
    </div>
  );
}

function Brand() {
  const { t } = useTranslation();
  const { styles } = useStyles();

  return (
    <div className={styles.brand}>
      <div className={styles.mark}>
        <ClockCircleOutlined />
      </div>
      <div>
        <div className={styles.productName}>{t('auth.login.productName')}</div>
        <div className={styles.productTagline}>{t('auth.login.productTagline')}</div>
      </div>
    </div>
  );
}
