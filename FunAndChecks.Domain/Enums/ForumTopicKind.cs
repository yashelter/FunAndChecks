namespace FunAndChecks.Domain.Enums;

/// <summary>Вид чата: тема раздела (предмет или «Общее»), личный чат двоих, «Избранное» одного админа или групповой чат.</summary>
public enum ForumTopicKind
{
    Section = 0,
    Direct = 1,
    Saved = 2,
    Group = 3,
}
