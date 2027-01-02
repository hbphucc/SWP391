import { useEffect } from "react";
import { App } from "antd";

type Options = {
  level?: "error" | "warning";
  /** Always show `fallback`, for screens that do not repeat what the server said. */
  hideDetail?: boolean;
};

/** Shows a toast once for each new error, such as the `error` of a query. */
export function useErrorToast(error: unknown, fallback: string, { level = "error", hideDetail = false }: Options = {}) {
  const { message } = App.useApp();

  useEffect(() => {
    if (error) message[level](error instanceof Error && !hideDetail ? error.message : fallback);
  }, [error, fallback, level, hideDetail, message]);
}
