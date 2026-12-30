import { useStyles } from './TenantBadge.styles';

/**
 * The tenant the caller works in, as the root of the breadcrumb. Not a link and not
 * a switcher: a person belongs to exactly one tenant (ADR-0040).
 */
export function TenantBadge({ name }: { name: string }) {
  const { styles } = useStyles();
  return (
    <span className={styles.root}>
      {/* The first two letters, not a person's initials: "Acme s.r.l." is AC, not AS. */}
      <span className={styles.mark} aria-hidden>
        {name.slice(0, 2).toUpperCase()}
      </span>
      <span className={styles.name} title={name}>
        {name}
      </span>
    </span>
  );
}
