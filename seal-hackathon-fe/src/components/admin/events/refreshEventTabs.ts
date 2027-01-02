import type { Query, QueryClient } from "@tanstack/react-query";

/**
 * Loads again what the tabs of one event keep under [name, eventId]. The tabs stay mounted
 * while hidden, so going back to one does not do that by itself.
 */
export async function refreshEventTabs(queryClient: QueryClient, eventId: string) {
  const ofThisEvent = (query: Query) => query.queryKey[1] === eventId;
  // A first load still on its way is not repeated, and would bring the answer from before the change.
  await queryClient.cancelQueries({ predicate: (query) => ofThisEvent(query) && query.state.data === undefined });
  await queryClient.invalidateQueries({ predicate: ofThisEvent });
}
