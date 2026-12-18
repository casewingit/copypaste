using System;
using System.Threading;

namespace Copypaste
{
    internal sealed class SingleInstance : IDisposable
    {
        private const string StartupLockName = @"Local\Copypaste.StartupLock.v1";
        private const string RunningMutexName = @"Local\Copypaste.Running.v1";
        private const string ShutdownEventName = @"Local\Copypaste.Shutdown.v1";

        private Mutex _runningMutex;
        private EventWaitHandle _shutdownEvent;
        private Thread _watcherThread;
        private volatile bool _disposed;

        /// <summary>
        /// 먼저 실행 중이던 Copypaste가 있으면 종료 신호를 보내고 이어받는다.
        /// </summary>
        public bool Acquire(Action onShutdownRequested)
        {
            using (var startupLock = new Mutex(false, StartupLockName))
            {
                var lockTaken = false;
                try
                {
                    try { lockTaken = startupLock.WaitOne(5000); }
                    catch (AbandonedMutexException) { lockTaken = true; }

                    if (!lockTaken) return false;

                    _shutdownEvent = new EventWaitHandle(false, EventResetMode.ManualReset, ShutdownEventName);
                    _runningMutex = new Mutex(false, RunningMutexName);

                    var acquired = TryWaitMutex(_runningMutex, 0);
                    if (!acquired)
                    {
                        // 이전 인스턴스에 종료 신호 전송 후 해제 대기
                        _shutdownEvent.Set();
                        acquired = TryWaitMutex(_runningMutex, 5000);
                        if (!acquired)
                        {
                            Dispose();
                            return false;
                        }
                        Config.Log("먼저 실행 중이던 Copypaste를 종료하고 이어받음");
                    }

                    _shutdownEvent.Reset();
                    _watcherThread = new Thread(() =>
                    {
                        try
                        {
                            _shutdownEvent.WaitOne();
                            if (!_disposed && onShutdownRequested != null)
                            {
                                onShutdownRequested();
                            }
                        }
                        catch
                        {
                        }
                    })
                    {
                        IsBackground = true,
                        Name = "Copypaste.ShutdownWatcher"
                    };
                    _watcherThread.Start();
                    return true;
                }
                finally
                {
                    if (lockTaken)
                    {
                        try { startupLock.ReleaseMutex(); } catch { }
                    }
                }
            }
        }

        public static void SignalRunningInstanceToExit()
        {
            try
            {
                using (var ev = new EventWaitHandle(false, EventResetMode.ManualReset, ShutdownEventName))
                {
                    ev.Set();
                }
                using (var running = new Mutex(false, RunningMutexName))
                {
                    if (TryWaitMutex(running, 4000))
                    {
                        try { running.ReleaseMutex(); } catch { }
                    }
                }
            }
            catch
            {
            }
        }

        private static bool TryWaitMutex(Mutex m, int timeoutMs)
        {
            try
            {
                return m.WaitOne(timeoutMs);
            }
            catch (AbandonedMutexException)
            {
                return true;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_shutdownEvent != null)
                {
                    _shutdownEvent.Set();
                    _shutdownEvent.Dispose();
                    _shutdownEvent = null;
                }
            }
            catch
            {
            }
            try
            {
                if (_runningMutex != null)
                {
                    try { _runningMutex.ReleaseMutex(); } catch { }
                    _runningMutex.Dispose();
                    _runningMutex = null;
                }
            }
            catch
            {
            }
        }
    }
}
