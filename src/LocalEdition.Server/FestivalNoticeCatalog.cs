using System.Collections.ObjectModel;
namespace LocalEdition.Server;

public sealed record FestivalNoticeTemplate(uint Id, uint Dmtype, string Text);
public static class FestivalNoticeCatalog
{
    public const string SourceSha256 = "30D6076C6A93E045C823CC86895D3004AADBBB77CD0AB5C41375A93A7AF6AC2B";
    public static IReadOnlyList<FestivalNoticeTemplate> Rows { get; } = new ReadOnlyCollection<FestivalNoticeTemplate>(new FestivalNoticeTemplate[]
    {
        new(1, 1, "%s从兜里掏出一只米老鼠，送给%s，萌萌的说道：祝你鼠年棒棒哒。"),
        new(2, 1, "%s给%s送去的一盒年糕，留言道：吃货，小心黏牙。"),
        new(3, 1, "新年爆竹声声，%s甜蜜的对%s说道：新的一年，我们可以把纯洁的友谊再升华一下吗？"),
        new(4, 2, "%s在吃饺子的时候，发现了一张纸条，上面写着：%s祝你新年好运，万事如意。"),
        new(5, 1, "年关将近，%s恶狠狠的敲开%s的门，吼道：过年了，你欠我的五块钱该还了吧？"),
        new(6, 1, "%s向%s扔出一颗雪球，说道：天气太冷了，我们来活动活动筋骨吧。"),
        new(7, 1, "%s拿出一把红包，贱贱的对%s说道：师太，你就从了老衲吧！"),
        new(8, 1, "新年到来，%s送给%s一副对联：鹊语红梅放，鼠年喜气浓！"),
        new(9, 1, "新年倒计时将至，%s拉起%s的手，说道：新年我们还要一起加油哦！"),
        new(10, 1, "新春佳节，%s亲手为%s制作了花灯，上面写道：祝福满满，全部给你。"),
        new(11, 1, "%s羞涩的邀请%s一起贴年画，趁机说出新年祝福。"),
        new(12, 1, "%s伸出双手，笑嘻嘻的对%s说道：压岁钱，来一打。"),
        new(13, 1, "%s邀请%s一起贴窗花，一起迎接新春到来。"),
        new(14, 1, "新年钟声敲响，%s拉着%s的手，到户外放烟花驱赶年兽。"),
        new(15, 2, "%s收到了一封来自%s的邀请函，上面写到：今年团圆饭，怎能少了你？"),
        new(16, 2, "%s收到一封来自%s的新年贺卡：等我拾荒攒够了钱，就漂洋过海来看你。"),
        new(17, 1, "%s邀请%s一起贴门神，彼此祝福病邪不侵、开门迎财。"),
        new(18, 1, "%s手握大红包站在高处，对%s说道：今年你被大爷承包了！"),
        new(19, 1, "%s邀请%s一起点燃了鞭炮，面向北方迎接新年财神的到来。"),
        new(20, 1, "过年这天，%s大发慈悲，当街撒钱，%s默默的跟着捡了一路。"),
        new(21, 1, "大年初一，%s一大早就端着一晚汤圆来到%s床前，说道：昨晚辛苦你了。"),
        new(22, 1, "%s邀请%s一起赏花灯，默默的在许愿签上写下了自己的心愿。"),
        new(23, 1, "%s在神界日理万机，百忙之中听到了%s的新年愿望，回应道：你想太多了！"),
        new(24, 1, "%s邀请%s一起挂灯笼，彼此祝愿新年红红火火，吉星高照。"),
        new(25, 1, "过年这天，%s摆出了心形烟花，喊道：%s我爱你，我的心在燃烧。"),
        new(26, 3, "%s在这辞旧迎新之际，振臂高呼道：同志们辛苦了，同志们新年好！"),
        new(27, 3, "%s:祝广大修罗玩家新春快乐，鼠年大吉！"),
        new(28, 3, "%s:祝广大修罗玩家大吉大利，阖家安康！"),
        new(29, 3, "%s:祝广大修罗玩家百福临门，心想事成！"),
        new(30, 3, "%s:祝广大修罗玩家吉祥如意，万事大吉！"),
        new(31, 3, "%s:祝广大修罗玩家财源滚滚，岁岁平安！"),
        new(32, 3, "%s穿着福娃衣服，对广大修罗一拜道：恭喜发财，红包拿来！"),
        new(33, 3, "%s和瀚海帝君切磋中，突然瀚海帝君投出佛怒唐莲，只见空中立刻爆开四个字“新春快乐！”"),
        new(34, 3, "祭坛上，%s表情平静，淡淡的道：消耗万年修为为全体修罗祈福，我乐意！"),
        new(35, 3, "天空阴云密布，%s急急忙忙的跑出来喊道：下钱了，收红包了！"),
        new(36, 1, "丢，丢手绢，%s悄悄的把手绢丢在%s后面，小朋友们不要告诉他/她！"),
        new(37, 1, "%s大声的说道：%s，我的童养媳，我们今天就把事办了吧。"),
        new(38, 1, "%s拉着%s的手说道：相信我的誓言，我已经不是两三岁的孩子了，我四岁了。"),
        new(39, 1, "%s愤怒的说道：%s，3岁时你借我10块钱，说长大还10万，现在是兑现的时候了。"),
        new(40, 1, "%s害羞的对%s说道：人家就想和你玩过家家嘛！"),
        new(41, 1, "%s大声唱到：啊啊啊，黑猫警长！%s你这个偷米贼，给我站住。"),
        new(42, 1, "%s愤怒的对%s说道：出来聊天，从小我们七兄弟，就你爱隐身，你是隐身娃吗？"),
        new(43, 1, "%s对%s说道：今天什么节？你还在这里玩游戏，还不快回家带孩子。"),
        new(44, 1, "%s对%s唱道：大头儿子和小头爸爸，这不是咱俩的真实写照吗？"),
        new(45, 1, "你拍一，我拍一，我们一起开飞机。%s和%s快乐的玩在了一起。"),
        new(46, 1, "%s邀请%s玩躲猫猫，有谁想来当鬼的？"),
        new(47, 1, "%s力大无比，在拔河中取得了完胜，让%s摔了个狗趴。"),
        new(48, 1, "%s打弹珠赢光了%s的零花钱，他/她哭着回家找妈妈去了。"),
        new(49, 1, "%s向赵守拙先生告状，说%s把学校的滑滑梯坐坏了，受到了老师的表扬。"),
        new(50, 2, "%s对%s说道：那天你对我说要BOBO是什么意思，人家还小，不懂啦！"),
        new(51, 2, "%s愤怒的说道：%s你竟敢抢我棒棒糖，我的小宇宙要爆发了，天马流星拳！"),
        new(52, 2, "%s邀请%s一起玩跷跷板，因为身体过于肥胖，被对方残忍的拒绝。"),
        new(53, 2, "%s邀请%s玩跳房子时耍赖皮，两人友谊的小船说翻就翻。"),
        new(54, 2, "%s教会了%s跳橡皮筋，两人产生了爱情的火花。"),
        new(55, 2, "%s在和%s玩“翻绳套”时闹翻，表示要喝一口果奶静静。"),
        new(56, 2, "%s悄悄亲了%s一口，借口说这只是小伙伴之间纯洁的友谊。"),
        new(57, 3, "%s用萌萌哒的口吻说道：今天儿童节，我心理年龄7岁，你们必须给我买棒棒糖。"),
        new(58, 3, "%s说道：我也想过儿童节，谁来带我去玩，我要吃娃娃头！"),
        new(59, 3, "%s骄傲的说道：我有全套圣斗士纸画儿，有本事来赢我啊。"),
        new(60, 3, "%s兴奋的说道：现在是我的变身时刻，看我月月小兔要代表月亮消灭你们。"),
        new(61, 3, "%s在过家家里扮演了爸爸，谁想来当妈妈。"),
        new(62, 3, "%s说道：大家藏好了吗，我数三二一，找到了谁，谁就让我嘿嘿嘿。"),
        new(63, 3, "%s踢球时，砸坏了学校的窗户，正衡院长追了他/她三条街。"),
        new(64, 3, "六一儿童节这天%s忽然有点想妈妈，谁来安慰一下他/她。"),
        new(65, 3, "%s考了双百分，被玉小刚老师授予了小红花，受到了大家的嫉妒。"),
    });
    public static FestivalNoticeTemplate Require(uint id) => id is >= 1 and <= 65 ? Rows[checked((int)id - 1)] : throw new ArgumentException("templateId must be1–65.");
    public static string Render(FestivalNoticeTemplate template, string player, string? target)
    {
        var names = template.Dmtype switch { 1 => new[] { player, target! }, 2 => new[] { target!, player }, 3 => new[] { player }, _ => throw new InvalidDataException("Unknown original dmtype.") };
        var pieces = template.Text.Split("%s", StringSplitOptions.None);
        if (pieces.Length != names.Length + 1) throw new InvalidDataException("Original festival placeholder count conflicts with dmtype.");
        var result = pieces[0];
        for (var index = 0; index < names.Length; index++) result += names[index] + pieces[index + 1];
        return result;
    }
}
