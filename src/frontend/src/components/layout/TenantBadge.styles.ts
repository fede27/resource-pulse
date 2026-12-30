import { createStyles } from 'antd-style';

import { cyan } from '@/app/palette';

export const useStyles = createStyles(({ token, css }) => ({
  root: css`
    display: inline-flex;
    align-items: center;
    gap: ${token.paddingXS}px;
  `,
  // One fixed colour, distinct from the blue product mark in the sidebar: a colour
  // hashed from the name would look like an identity and could still collide.
  mark: css`
    width: 28px;
    height: 28px;
    border-radius: ${token.borderRadius}px;
    background: ${cyan[7]};
    color: ${token.colorWhite};
    display: inline-flex;
    align-items: center;
    justify-content: center;
    font-size: ${token.fontSizeSM}px;
    font-weight: 600;
    flex-shrink: 0;
  `,
  name: css`
    max-width: 240px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: ${token.colorText};
    font-size: ${token.fontSize}px;
    font-weight: 600;
  `,
}));
