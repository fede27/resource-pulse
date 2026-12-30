import { useCallback, useMemo } from 'react';
import { useQueryClient } from '@tanstack/react-query';

import { getMeGetQueryKey } from '@/api/generated/me/me';
import { getMembershipsGetAllQueryKey, useMembershipsGetAll } from '@/api/generated/memberships/memberships';
import { useResourcesGetAll } from '@/api/generated/resources/resources';
import { useRolesGetAll } from '@/api/generated/roles/roles';
import type { LoadResult, ResourceReadDto, RoleReadDto } from '@/api/generated/schemas';
import { mailPollInterval, membersOf, seatsOf, type Person } from './usersModel';

/** Who can enter, and how many seats that leaves. Owner only: `enabled` spares the others a 403. */
export function useMembers(enabled = true) {
  const query = useMembershipsGetAll({
    query: { enabled, refetchInterval: (q) => mailPollInterval(q.state.data) },
  });
  const queryClient = useQueryClient();

  const refresh = useCallback(
    () =>
      Promise.all([
        queryClient.invalidateQueries({ queryKey: getMembershipsGetAllQueryKey() }),
        // Linking one's own person changes which projects are "mine".
        queryClient.invalidateQueries({ queryKey: getMeGetQueryKey() }),
      ]),
    [queryClient],
  );

  return {
    members: useMemo(() => membersOf(query.data), [query.data]),
    seats: useMemo(() => seatsOf(query.data), [query.data]),
    isLoading: query.isPending,
    error: query.data ? null : query.error,
    retry: query.refetch,
    refresh,
  };
}

export function usePeople(): Person[] {
  const { data: people } = useResourcesGetAll();
  const { data: roles } = useRolesGetAll();
  return useMemo(() => {
    const roleRows = ((roles as LoadResult | undefined)?.data ?? []) as RoleReadDto[];
    const nameOf = new Map(roleRows.map((r) => [r.id, r.name]));
    return (((people as LoadResult | undefined)?.data ?? []) as ResourceReadDto[]).map((p) => ({
      ...p,
      roleName: nameOf.get(p.roleId ?? undefined) ?? null,
    }));
  }, [people, roles]);
}
