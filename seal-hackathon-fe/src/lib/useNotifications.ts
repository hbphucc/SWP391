import { useQuery } from "@tanstack/react-query";
import { apiRequest, type Paged } from "@/lib/api";

export type NotificationDto = {
  id: string;
  title: string;
  message: string;
  type: string;
  isRead: boolean;
  createdAt: string;
};

type NotificationPage = Paged<NotificationDto> & {
  /** Unread on every page, not only this one. */
  unread: number;
};

/**
 * The top bar, dashboard and notifications page share this cache. After changing a
 * notification, invalidate ["notifications"] to refresh all of them.
 */
export function useNotifications(page = 1) {
  return useQuery({
    queryKey: ["notifications", page],
    queryFn: () => apiRequest<NotificationPage>(`/notifications?page=${page}`),
  });
}
