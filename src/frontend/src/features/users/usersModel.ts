import dayjs from 'dayjs';

import {
  InvitationMailState,
  type MembershipListDto,
  type MembershipReadDto,
  type ResourceReadDto,
} from '@/api/generated/schemas';

export type Member = MembershipReadDto & { id: string };

export type Seats = { used: number; max: number; free: number };

/** Under this many a search box is more clutter than help. */
export const SEARCH_FROM = 9;

const QUEUED_POLL_MS = 4_000;
const RETRYING_POLL_MS = 60_000;

/** The name to call a member by: an invite has only its address. */
export const memberName = (m: MembershipReadDto): string => m.displayName || m.email || '';

export const membersOf = (list: MembershipListDto | undefined): Member[] =>
  (list?.members ?? []).filter((m): m is Member => !!m.id);

export function seatsOf(list: MembershipListDto | undefined): Seats {
  const used = membersOf(list).length;
  const max = list?.maxMembers ?? 0;
  return { used, max, free: Math.max(0, max - used) };
}

/** Whether the mail has not left: the one that is tried again counts, it has failed so far. */
export const hasMailFailed = (m: MembershipReadDto): boolean =>
  m.invitationMail === InvitationMailState.Failed || m.invitationMail === InvitationMailState.Retrying;

export function filterMembers(members: Member[], query: string): Member[] {
  const q = query.trim().toLowerCase();
  if (!q) return members;
  return members.filter((m) =>
    [m.displayName, m.email, m.resourceName].some((v) => v?.toLowerCase().includes(q)),
  );
}

/** The mail leaves within seconds of the invite: the page follows it without a reload. */
export function mailPollInterval(list: MembershipListDto | undefined): number | false {
  const states = membersOf(list).map((m) => m.invitationMail);
  if (states.includes(InvitationMailState.Queued)) return QUEUED_POLL_MS;
  if (states.includes(InvitationMailState.Retrying)) return RETRYING_POLL_MS;
  return false;
}

/** A planned person with the name of their role, which the API leaves as an id. */
export type Person = ResourceReadDto & { roleName?: string | null };

export type LinkablePerson = { id: string; name: string; email: string | null; roleName: string | null };

/** The people a member can be linked to: nobody else's, plus their own. */
export function linkablePeople(
  people: Person[],
  members: Member[],
  own?: Member | null,
): LinkablePerson[] {
  const taken = new Set(members.filter((m) => m.id !== own?.id).map((m) => m.resourceId));
  const free = people
    .filter((p) => !!p.id && !taken.has(p.id) && (p.isActive !== false || p.id === own?.resourceId))
    .map((p) => ({
      id: p.id!,
      name: p.name ?? '',
      email: p.email ?? null,
      roleName: p.roleName ?? null,
    }));
  // Linked, but not in the list we hold: without it the field would show a bare id.
  if (own?.resourceId && !free.some((p) => p.id === own.resourceId)) {
    free.push({ id: own.resourceId, name: own.resourceName ?? '', email: null, roleName: null });
  }
  return free.sort((a, b) => a.name.localeCompare(b.name));
}

export function personByAddress(people: LinkablePerson[], address: string): LinkablePerson | null {
  const wanted = address.trim().toLowerCase();
  return wanted ? (people.find((p) => p.email?.toLowerCase() === wanted) ?? null) : null;
}

const EMAIL_REGEX = /^[^@\s]+@[^@\s]+\.[^@\s]+$/;
export const isAddress = (value: string): boolean => EMAIL_REGEX.test(value.trim());

export const invitedOn = (m: MembershipReadDto): string => dayjs(m.createdAt).format('D MMMM');
