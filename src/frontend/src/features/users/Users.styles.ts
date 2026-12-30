import { createStyles } from 'antd-style';

export const useStyles = createStyles(({ token, css }) => ({
  banner: css`
    margin-block-end: ${token.margin}px;
  `,
  search: css`
    max-width: 320px;
    margin-block-end: ${token.margin}px;
  `,
  section: css`
    margin-block-end: ${token.marginLG}px;
  `,
  sectionHead: css`
    display: flex;
    align-items: baseline;
    gap: ${token.marginXS}px;
    margin-block-end: ${token.marginXS}px;
  `,
  sectionTitle: css`
    font-size: ${token.fontSizeLG}px;
    font-weight: 600;
  `,
  sectionCount: css`
    color: ${token.colorTextTertiary};
  `,
  table: css`
    background: ${token.colorBgContainer};
    border: 1px solid ${token.colorBorderSecondary};
    border-radius: ${token.borderRadiusLG}px;
    overflow: hidden;
    tbody tr {
      cursor: pointer;
    }
  `,
  who: css`
    display: flex;
    align-items: center;
    gap: ${token.marginSM}px;
    min-width: 0;
  `,
  whoText: css`
    min-width: 0;
  `,
  /* The keyboard's way into the row: the click itself is the row's. */
  rowButton: css`
    display: block;
    max-width: 100%;
    padding: 0;
    border: 0;
    background: none;
    font: inherit;
    font-weight: 500;
    color: ${token.colorText};
    text-align: start;
    cursor: pointer;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  `,
  secondary: css`
    font-size: ${token.fontSizeSM}px;
    color: ${token.colorTextTertiary};
    overflow: hidden;
    text-overflow: ellipsis;
  `,
  absent: css`
    color: ${token.colorTextQuaternary};
  `,
  noResults: css`
    padding-block: ${token.paddingLG}px;
    color: ${token.colorTextSecondary};
  `,
  block: css`
    margin-block-end: ${token.marginLG}px;
  `,
  label: css`
    font-weight: 600;
    margin-block-end: ${token.marginXS}px;
  `,
  optional: css`
    font-weight: 400;
    color: ${token.colorTextTertiary};
  `,
  hint: css`
    margin-block-start: ${token.marginXXS}px;
    font-size: ${token.fontSizeSM}px;
    color: ${token.colorTextTertiary};
  `,
  note: css`
    margin-block-start: ${token.marginXS}px;
  `,
  levels: css`
    display: flex;
    flex-direction: column;
    gap: ${token.marginSM}px;
  `,
  levelName: css`
    display: block;
    font-weight: 500;
  `,
  levelText: css`
    display: block;
    font-size: ${token.fontSizeSM}px;
    color: ${token.colorTextTertiary};
  `,
  fullWidth: css`
    width: 100%;
  `,
  addressRow: css`
    display: flex;
    align-items: baseline;
    justify-content: space-between;
    gap: ${token.marginXS}px;
    overflow-wrap: anywhere;
  `,
  actions: css`
    display: flex;
    flex-wrap: wrap;
    gap: ${token.marginXS}px;
    margin-block-start: ${token.marginXS}px;
  `,
  footerNote: css`
    flex: 1;
    align-self: center;
    font-size: ${token.fontSizeSM}px;
    color: ${token.colorTextTertiary};
  `,
  danger: css`
    margin-block-start: ${token.marginLG}px;
    padding-block-start: ${token.margin}px;
    border-block-start: 1px solid ${token.colorBorderSecondary};
  `,
}));
