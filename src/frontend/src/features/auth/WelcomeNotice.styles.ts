import { createStyles } from 'antd-style';

export const useStyles = createStyles(({ token, css }) => ({
  root: css`
    margin: ${token.margin}px ${token.marginLG}px 0;
  `,
}));
