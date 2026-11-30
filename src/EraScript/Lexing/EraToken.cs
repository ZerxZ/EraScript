using EraScript.Diagnostics;

namespace EraScript.Lexing;

public enum EraTokenKind
{
    // 字面量与标识符
    Identifier,
    IntLiteral,
    FloatLiteral,
    StringLiteral,
    TemplateString,

    // 关键字
    Let,
    Const,
    Function,
    Return,
    If,
    Else,
    While,
    For,
    Of,
    In,
    Not,
    Is,
    Switch,
    Case,
    When,
    With,
    Enum,
    Record,
    Class,
    Interface,
    New,
    This,
    Public,
    Private,
    ReadOnly,
    Static,
    Get,
    Set,
    Constructor,
    Import,
    Export,
    Partial,
    From,
    Include,
    Defaults,
    True,
    False,
    Null,
    Break,
    Continue,
    Defer,
    Using,

    // Lua 超集关键字（使标准 Lua 写法在 .ers 中天然合法）
    Local,         // local
    Then,          // then
    ElseIf,        // elseif
    End,           // end
    Do,            // do
    Repeat,        // repeat
    Until,         // until

    // 编译期指令（借鉴 Jai）
    HashAssert,    // #assert
    HashRun,       // #run
    HashComplete,  // #complete
    HashThrough,   // #through
    Hash,          // #（Lua 长度运算符 #arr / #str）

    // 配置块关键字（统一英文规范、精简对象优先核心；其他业务实体通过 .ers record 或 RegisterConfigKind 按需扩展）
    Chara,
    Talent,
    Flag,
    Item,
    Location,
    Game,
    CustomConfigKind,

    // 运算符
    Plus,          // +
    Minus,         // -
    Star,          // *
    Slash,         // /
    Percent,       // %
    Bang,          // !
    Caret,         // ^
    Assign,        // =
    PlusAssign,    // +=
    MinusAssign,   // -=
    StarAssign,    // *=
    SlashAssign,   // /=
    CoalesceAssign,// ??=
    Equal,         // ==
    NotEqual,      // !=
    Less,          // <
    LessEqual,     // <=
    Greater,       // >
    GreaterEqual,  // >=
    And,           // &&
    Or,            // ||
    Arrow,         // =>
    Pipe,          // |>
    QuestionDot,   // ?.
    Coalesce,      // ??
    Range,         // ..
    RangeInclusive,// ..=
    Spread,        // ...
    Question,      // ?
    Colon,         // :
    Bar,           // |

    // 分隔符
    LParen,        // (
    RParen,        // )
    LBrace,        // {
    RBrace,        // }
    LBracket,      // [
    RBracket,      // ]
    Comma,         // ,
    Dot,           // .
    Semicolon,     // ;
    At,            // @
}

public readonly record struct EraToken(
    EraTokenKind Kind,
    string Text,
    SourceSpan Span)
{
    public override string ToString() => $"{Kind}('{Text}')@{Span.Line}:{Span.Column}";
}
