import type { AppRole, InvitationDto } from '@/api/generated/schemas';

// What crosses the trip to the identity provider and back (ADR-0042). An account can
// only be created against an authorization request, and asking for one leaves the page:
// the tab remembers which invitation was being accepted, and how.

/** `google` still has to start; once it has, it must not start again on its own. */
export type InvitationChoice = 'google' | 'googleStarted' | 'password';

export type AcceptedInvitation = {
  token: string;
  choice: InvitationChoice;
  organization: string;
  email: string;
  level: AppRole;
};

/** Shown once, inside, to somebody who has just come in from an invitation. */
export type Welcome = { organization: string; level: AppRole };

const INVITATION_KEY = 'timesloth.invitation';
const WELCOME_KEY = 'timesloth.welcome';

function read<T>(key: string): T | null {
  try {
    const raw = window.sessionStorage.getItem(key);
    return raw ? (JSON.parse(raw) as T) : null;
  } catch {
    return null;
  }
}

const write = (key: string, value: unknown) => window.sessionStorage.setItem(key, JSON.stringify(value));

export const readInvitation = () => read<AcceptedInvitation>(INVITATION_KEY);
export const forgetInvitation = () => window.sessionStorage.removeItem(INVITATION_KEY);

export function rememberInvitation(token: string, invitation: InvitationDto, choice: InvitationChoice): void {
  write(INVITATION_KEY, {
    token,
    choice,
    organization: invitation.organization ?? '',
    email: invitation.email ?? '',
    level: invitation.role,
  } satisfies AcceptedInvitation);
}

export function markGoogleStarted(invitation: AcceptedInvitation): void {
  write(INVITATION_KEY, { ...invitation, choice: 'googleStarted' } satisfies AcceptedInvitation);
}

export const readWelcome = () => read<Welcome>(WELCOME_KEY);
export const forgetWelcome = () => window.sessionStorage.removeItem(WELCOME_KEY);
export const announceWelcome = (welcome: Welcome) => write(WELCOME_KEY, welcome);

/** The way back to the invitation's own page. */
export const invitationPath = (token: string) => `/login/invite#${token}`;
