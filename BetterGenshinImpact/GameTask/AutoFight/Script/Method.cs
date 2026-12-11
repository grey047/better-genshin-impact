using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Script;

public class Method
{
    public static readonly Method Skill = new(["skill", "e"]);
    public static readonly Method Burst = new(["burst", "q"]);
    public static readonly Method Attack = new(["attack", "普攻", "普通攻击"]);
    public static readonly Method Charge = new(["charge", "重击"]);
    public static readonly Method Wait = new(["wait", "after", "等待"]);
    public static readonly Method Ready = new(["ready", "完成"]);
    public static readonly Method Check = new(["check", "检测"]);

    public static readonly Method Approach = new(["approach", "接近"]);

    /// <summary>贴身：按接敌监视看到的怪（血条、箭头、怪物模型，或最近看到过的血条方向）转过去走近，不冲刺；需要打开接敌辅助</summary>
    public static readonly Method Stick = new(["stick", "贴身"]);

    /// <summary>明确确认芙宁娜的黑/白形态后才返回。</summary>
    public static readonly Method Furina = new(["furina"]);

    public static readonly Method Walk = new(["walk", "行走"]);
    public static readonly Method W = new(["w"]);
    public static readonly Method A = new(["a"]);
    public static readonly Method S = new(["s"]);
    public static readonly Method D = new(["d"]);

    public static readonly Method Aim = new(["aim", "r", "瞄准"]);
    public static readonly Method Dash = new(["dash", "冲刺"]);
    public static readonly Method Jump = new(["jump", "j", "跳跃"]);

    // 宏
    public static readonly Method MouseDown = new(["mousedown"]);
    public static readonly Method MouseUp = new(["mouseup"]);
    public static readonly Method Click = new(["click"]);
    public static readonly Method MoveBy = new(["moveby"]);
    public static readonly Method KeyDown = new(["keydown"]);
    public static readonly Method KeyUp = new(["keyup"]);
    public static readonly Method KeyPress = new(["keypress"]);
    public static readonly Method Scroll = new(["scroll", "verticalscroll"]);
    public static readonly Method Round = new(["round"]);

    public static IEnumerable<Method> Values
    {
        get
        {
            yield return Skill;
            yield return Burst;
            yield return Attack;
            yield return Charge;
            yield return Wait;
            yield return Ready;
            yield return Check;

            yield return Approach;
            yield return Stick;
            yield return Furina;
            yield return Walk;
            yield return W;
            yield return A;
            yield return S;
            yield return D;

            // yield return Aim;
            yield return Dash;
            yield return Jump;

            // 宏
            yield return MouseDown;
            yield return MouseUp;
            yield return Click;
            yield return MoveBy;
            yield return KeyDown;
            yield return KeyUp;
            yield return KeyPress;
            yield return Scroll;
            yield return Round;
        }
    }

    /// <summary>
    /// 别名
    /// </summary>
    public List<string> Alias { get; private set; }

    public Method(List<string> alias)
    {
        Alias = alias;
    }

    public static Method GetEnumByCode(string method)
    {
        foreach (var m in Values)
        {
            if (m.Alias.Contains(method))
            {
                return m;
            }
        }

        Logger.LogError($"战斗策略脚本中出现未知的方法：{method}");
        throw new ArgumentException($"战斗策略脚本中出现未知的方法：{method}");
    }
}
