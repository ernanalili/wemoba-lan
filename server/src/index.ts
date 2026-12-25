import process from 'node:process';
import { loadConfigFromEnv, resolveActiveCreateRoomSecret } from './config.ts';
import { closeFileLogging, configureFileLogging, logger } from './logger.ts';
import { WeMobaLanServer } from './server.ts';

async function main(): Promise<void> {
  const config = loadConfigFromEnv(process.env);
  configureFileLogging(config.logDir, config.logRetentionDays);
  const server = new WeMobaLanServer(config);

  const bound = await server.start();
  logger.info('SERVER', 'server_started', {
    tcp: `${bound.tcp.host}:${bound.tcp.port}`,
    http: `${bound.http.host}:${bound.http.port}`,
    tickMs: config.tickMs,
    loadTimeoutMs: config.loadTimeoutMs,
    heartbeatTimeoutMs: config.heartbeatTimeoutMs,
    lobbyDisconnectGraceMs: config.lobbyDisconnectGraceMs,
    autoAiGraceMs: config.autoAiGraceMs,
    abandonedMatchTtlMs: config.abandonedMatchTtlMs,
    maxRooms: config.maxRooms,
    maxConnsPerIp: config.maxConnsPerIp,
    minClientBuild: config.minClientBuild,
    logDir: config.logDir || 'stdout_only',
    logRetentionDays: config.logRetentionDays,
    createSecret:
      resolveActiveCreateRoomSecret(config).length > 0 ? 'enabled' : 'disabled',
    createSecretMode:
      config.createRoomSecretFile.length > 0 ? 'hot_file' : 'env',
  });

  let shuttingDown = false;
  const shutdown = async (signal: string): Promise<void> => {
    if (shuttingDown) {
      return;
    }
    shuttingDown = true;
    const forceExitTimer = setTimeout(() => {
      logger.warn('SERVER', 'server_stop_forced_exit', { signal });
      process.exit(0);
    }, 5000);
    forceExitTimer.unref();

    logger.info('SERVER', 'server_stopping', {
      signal,
      activeRooms: server.roomManager.getRoomCount(),
      connectedClients: server.roomManager.getConnectedSessionCount(),
    });
    await server.stop();
    clearTimeout(forceExitTimer);
    logger.info('SERVER', 'server_stopped', { signal });
    closeFileLogging();
    process.exit(0);
  };

  process.on('SIGINT', () => {
    void shutdown('SIGINT');
  });
  process.on('SIGTERM', () => {
    void shutdown('SIGTERM');
  });
}

main().catch((err: unknown) => {
  const e = err as NodeJS.ErrnoException;
  logger.error('SERVER', 'server_fatal_error', {
    code: e?.code ?? 'FATAL',
    message: e?.message ?? String(err),
  });
  process.exit(1);
});
