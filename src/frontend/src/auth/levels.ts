import type { TFunction } from 'i18next';

import { AppRole } from '@/api/generated/schemas';

// The words for the three access levels, in one place. On screen it is always a
// "livello di accesso": "ruolo" is taken by the planning roles (developer, analyst).

export const LEVELS: readonly AppRole[] = [AppRole.Viewer, AppRole.Planner, AppRole.Owner];

export function levelName(t: TFunction, level: AppRole | undefined): string {
  switch (level) {
    case AppRole.Owner:
      return t('access.roleOwner');
    case AppRole.Planner:
      return t('access.rolePlanner');
    default:
      return t('access.roleViewer');
  }
}

export function levelDescription(t: TFunction, level: AppRole): string {
  switch (level) {
    case AppRole.Owner:
      return t('access.ownerDescription');
    case AppRole.Planner:
      return t('access.plannerDescription');
    default:
      return t('access.viewerDescription');
  }
}

/** Completes "Potrai …" and "Puoi …". */
export function levelAbility(t: TFunction, level: AppRole | undefined): string {
  switch (level) {
    case AppRole.Owner:
      return t('access.ownerAbility');
    case AppRole.Planner:
      return t('access.plannerAbility');
    default:
      return t('access.viewerAbility');
  }
}
