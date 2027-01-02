import { useSyncExternalStore } from "react";

const subscribe = () => () => {};

/** False on the server and while hydrating, so both render the same; true after that. */
export function useHydrated() {
  return useSyncExternalStore(subscribe, () => true, () => false);
}
