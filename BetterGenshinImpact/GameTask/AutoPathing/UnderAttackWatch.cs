using System.Threading;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 走在路上是不是正在挨打，纯计算，便于单元测试：场上角色掉了血，而且刚刚还看得到怪。
/// 只掉血、看不到怪的不算：摔的、毒的、冻的，停下来打也没用；只看到怪、没掉血的也不算：远处的怪多半没理人。
/// </summary>
/// <remarks>来历：2026-12-16 层岩带路，第 6 秒被遗迹守卫的导弹打掉三成多血，又接着朝它走了 6 秒，被打倒。</remarks>
public sealed class UnderAttackWatch
{
    /// <summary>掉了这么多血（占满血的比例）才算，血条读数本身有一两个百分点的抖动</summary>
    private const double MinDrop = 0.05;

    /// <summary>这么久以内看到过怪都算看得到（秒）：被打飞、镜头晃一下的时候常有几张认不出来</summary>
    private const double EnemyMemory = 3;

    /// <summary>开始看以后血最多的时候是多少；还没读到过为空</summary>
    private double? _best;

    /// <summary>上一次看到怪的时刻（秒）。认图在后台线程，所以读写都走 <see cref="Volatile"/></summary>
    private double _enemyAt = double.NegativeInfinity;

    /// <summary>告诉它这一刻看到怪了，可以在别的线程上调用</summary>
    /// <param name="seconds">截图的时刻（秒）</param>
    public void SawEnemy(double seconds) => Volatile.Write(ref _enemyAt, seconds);

    /// <summary>刚刚还看得到怪</summary>
    /// <param name="seconds">当前时刻（秒）</param>
    public bool EnemyNear(double seconds) => seconds - Volatile.Read(ref _enemyAt) <= EnemyMemory;

    /// <summary>看一眼血量，返回是不是正在挨打</summary>
    /// <param name="health">场上角色血量，0～1；读不到为空</param>
    /// <param name="seconds">当前时刻（秒）</param>
    public bool Observe(double? health, double seconds)
    {
        if (health is not { } now)
        {
            return false;
        }

        if (_best is not { } best || now > best)
        {
            _best = now;
            return false;
        }

        return best - now >= MinDrop && EnemyNear(seconds);
    }

    /// <summary>从头看起：打完一场，或者换了人</summary>
    public void Reset()
    {
        _best = null;
        Volatile.Write(ref _enemyAt, double.NegativeInfinity);
    }
}
