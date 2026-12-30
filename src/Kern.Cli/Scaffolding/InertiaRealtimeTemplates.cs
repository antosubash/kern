namespace Kern.Cli.Scaffolding;

internal static class InertiaRealtimeTemplates
{
    public static string UseKernLiveTs() =>
        """
        import { router, usePage } from "@inertiajs/react";
        import { type HubConnection, HubConnectionBuilder, HubConnectionState } from "@microsoft/signalr";
        import { useEffect, useRef, useState } from "react";

        export type KernLiveStatus = "idle" | "connecting" | "connected" | "reconnecting";

        interface KernLiveMetadata {
          readonly hubUrl: string;
          readonly channels: ReadonlyMap<string, readonly string[]>;
          readonly channelKey: string;
        }

        const RELOAD_DEBOUNCE_MS = 75;

        function isRecord(value: unknown): value is Record<string, unknown> {
          return typeof value === "object" && value !== null && !Array.isArray(value);
        }

        function readProperty(obj: object, key: string): unknown {
          for (const [entryKey, value] of Object.entries(obj)) {
            if (entryKey === key) {
              return value;
            }
          }
          return undefined;
        }

        function parseLiveMetadata(props: object): KernLiveMetadata | null {
          const rawMeta = readProperty(props, "_kernLive");
          if (!isRecord(rawMeta)) {
            return null;
          }

          const hubUrl = readProperty(rawMeta, "hubUrl");
          const rawChannels = readProperty(rawMeta, "channels");
          if (typeof hubUrl !== "string" || hubUrl.length === 0 || !isRecord(rawChannels)) {
            return null;
          }

          const channels = new Map<string, readonly string[]>();
          const channelNames: string[] = [];

          for (const [channel, rawPropKeys] of Object.entries(rawChannels)) {
            if (channel.length === 0 || !Array.isArray(rawPropKeys)) {
              continue;
            }

            const propKeys = rawPropKeys.filter(
              (entry): entry is string => typeof entry === "string" && entry.length > 0,
            );
            if (propKeys.length === 0) {
              continue;
            }

            channels.set(channel, propKeys);
            channelNames.push(channel);
          }

          if (channelNames.length === 0) {
            return null;
          }

          channelNames.sort();
          return {
            hubUrl,
            channels,
            channelKey: channelNames.join(","),
          };
        }

        function extractEventChannel(message: unknown): string | null {
          if (!isRecord(message)) {
            return null;
          }

          const channel = readProperty(message, "channel");
          return typeof channel === "string" && channel.length > 0 ? channel : null;
        }

        async function subscribeChannels(
          connection: HubConnection,
          channels: readonly string[],
        ): Promise<void> {
          await Promise.all(
            channels.map((channel) => connection.invoke("Subscribe", channel).catch(() => undefined)),
          );
        }

        async function unsubscribeChannels(
          connection: HubConnection,
          channels: readonly string[],
        ): Promise<void> {
          await Promise.all(
            channels.map((channel) => connection.invoke("Unsubscribe", channel).catch(() => undefined)),
          );
        }

        export function useKernLive(): KernLiveStatus {
          const { props } = usePage();
          const metadata = parseLiveMetadata(props);
          const hubUrl = metadata?.hubUrl ?? null;
          const channelKey = metadata?.channelKey ?? "";

          const channelsRef = useRef<ReadonlyMap<string, readonly string[]>>(
            metadata?.channels ?? new Map(),
          );
          channelsRef.current = metadata?.channels ?? new Map();

          const [status, setStatus] = useState<KernLiveStatus>("idle");

          useEffect(() => {
            if (hubUrl === null || channelKey.length === 0) {
              setStatus("idle");
              return;
            }

            let cancelled = false;
            let debounceTimer: number | null = null;
            const pendingProps = new Set<string>();
            const subscribedChannels = Array.from(channelsRef.current.keys());

            const connection = new HubConnectionBuilder().withUrl(hubUrl).withAutomaticReconnect().build();

            const flushReload = () => {
              debounceTimer = null;
              if (cancelled || pendingProps.size === 0) {
                pendingProps.clear();
                return;
              }

              const only = Array.from(pendingProps);
              pendingProps.clear();
              router.reload({ only });
            };

            connection.on("kern:event", (message: unknown) => {
              if (cancelled) {
                return;
              }

              const channel = extractEventChannel(message);
              if (channel === null) {
                return;
              }

              const propKeys = channelsRef.current.get(channel);
              if (!propKeys || propKeys.length === 0) {
                return;
              }

              for (const propKey of propKeys) {
                pendingProps.add(propKey);
              }

              if (debounceTimer !== null) {
                window.clearTimeout(debounceTimer);
              }

              debounceTimer = window.setTimeout(flushReload, RELOAD_DEBOUNCE_MS);
            });

            connection.onreconnecting(() => {
              if (!cancelled) {
                setStatus("reconnecting");
              }
            });

            connection.onreconnected(() => {
              if (cancelled) {
                return;
              }

              setStatus("connected");
              void subscribeChannels(connection, subscribedChannels);
            });

            connection.onclose(() => {
              if (!cancelled) {
                setStatus("idle");
              }
            });

            setStatus("connecting");
            void connection
              .start()
              .then(() => {
                if (cancelled) {
                  return;
                }

                setStatus("connected");
                return subscribeChannels(connection, subscribedChannels);
              })
              .catch(() => {
                if (!cancelled) {
                  setStatus("idle");
                }
              });

            return () => {
              cancelled = true;
              if (debounceTimer !== null) {
                window.clearTimeout(debounceTimer);
                debounceTimer = null;
              }
              pendingProps.clear();
              if (connection.state === HubConnectionState.Connected) {
                void unsubscribeChannels(connection, subscribedChannels).finally(() => {
                  void connection.stop().catch(() => undefined);
                });
              } else {
                void connection.stop().catch(() => undefined);
              }
            };
          }, [hubUrl, channelKey]);

          return status;
        }

        """;
}
