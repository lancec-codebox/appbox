using Xunit;

namespace IndexNode.Tests;

/// <summary>2026-12-21 (owner, g-EwGZwSrAjTo): a credit slot is split into persons; two persons are never one actor string.</summary>
public class CreditNamesTests
{
    static string[] P(string s) => CreditNames.Persons(s).Select(p => p.ToString()).ToArray();

    [Fact]
    public void Two_persons_each_as_zh_and_romanization_are_two()
    {
        Assert.Equal(["张庭睿 / Zhang Ting Rui", "蓝博 / Lan Bo"], P("张庭睿 / Zhang Ting Rui           蓝博 / Lan Bo"));
        Assert.Equal(["Wang Sijin / 王思瑾", "Wang Ailing / 王蔼玲"], P("Wang Sijin 王思瑾 / Wang Ailing 王蔼玲"));
        Assert.Equal(["Qin Chen Chen", "Li Jia Chen / 李佳琛"], P("Qin Chen Chen / Li Jia Chen/李佳琛"));
    }

    [Fact]
    public void Two_names_with_nothing_shared_are_two()
    {
        Assert.Equal(["Jiang Yao", "Chu Wu"], P("Jiang Yao / Chu Wu"));
        Assert.Equal(["杨伊璐", "杨咩咩"], P("杨伊璐&杨咩咩"));
    }

    [Fact]
    public void Variants_of_one_name_stay_one_person_with_aliases()
    {
        Assert.Equal(["涂蕊 / 塗蕊"], P("涂蕊 / 塗蕊"));
        Assert.Equal(["Yang Peng Cheng / 杨鹏丞 / Yang Pengcheng"], P("Yang Peng Cheng / Yang Pengcheng (杨鹏丞)"));
        Assert.Equal(["邢航銘 / 銘汐"], P("邢航銘(銘汐)"));
        Assert.Equal(["羽翎 / 陳羽翎"], P("羽翎 / 陳羽翎"));
        Assert.Equal(["黃盈 / 黃壹壹"], P("黃盈（黃壹壹）"));
        Assert.Equal(["王小橙 / 王学敏"], P("王小橙（原名王学敏）"));
    }

    [Fact]
    public void The_credit_line_gives_each_person_and_the_cast_check_refuses_two_in_one_actor()
    {
        Assert.Equal(["张庭睿", "Zhang Ting Rui", "蓝博", "Lan Bo"], Entry.ActorCredits("ML：张庭睿 / Zhang Ting Rui           蓝博 / Lan Bo\n\n💕 If there are any issues"));
        Assert.Equal(2, CreditNames.Persons("Zhang Ting Rui / Lan Bo").Count);
        Assert.Single(CreditNames.Persons("Li Lei"));
    }
}
