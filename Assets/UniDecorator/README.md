# UniDecorator

Unity で Python の decorator のような書き味を実現するライブラリです。
メソッドに属性を付けるだけで、例外の自動 catch、ログ、リトライといった
横断的な処理を差し込めます。

```csharp
[AutoCatch]
public void Save(string slot, int version) { /* 例外はログされて飲まれる */ }

[AutoCatch]
public int Load(string slot) { /* 例外時は default(int) が返る */ }

[Log]
public void Start() { /* Unity のメッセージ関数にもそのまま付けられる */ }
```

## 特徴

- **属性を付けるだけ**。デコレータ自体は普通の C# の属性クラスとして書けます。
  デコレータごとにウィーバー（IL 後処理）を書く必要はありません
- **書き方は1つだけ**。デコレータは
  `public override void Decorate(InvocationContext ctx)` を1つ定義します。
  引数の個数・型、戻り値の有無によらず、同じ定義が全メソッドをカバーします
- **アロケーションなし**。`Decorate` 本体は対象メソッドへインライン展開され、
  `ctx.Proceed()` は元本体への直接コールに置換されます。デリゲート、
  クロージャ、`object[]`、Contextオブジェクトは生成されません。
  例外が起きなければ手書きの try/catch と同じコストです
- **実行時リフレクションなし**。メソッド名などの情報はコンパイル時に
  文字列定数として埋め込まれます
- **IL2CPP でも動作する設計**。ウィービングは IL2CPP 変換より前に行われるため、
  AOT ビルドでもそのまま使えるはずで、リフレクション前提の実装でありがちな
  ストリッピング問題もありません。ただし v2 では IL2CPP 実機ビルドは未確認です
- **Runtime の依存なし**。`UniDecorator.Runtime` は UnityEngine にも依存しません。
  CodeGen 側は `Unity.CompilationPipeline.Common`（Unity Editor 同梱）と
  Mono.Cecil（`com.unity.nuget.mono-cecil`、パッケージ依存として宣言済み）を
  使います

## 動作環境

- Unity 2022.3 以降を想定
- **v2 は実験的リリースです**。Unity 同梱 Roslyn + Mono.Cecil のハーネスで
  ウィービングと実行を確認していますが、Unity 実機でのコンパイル、
  Test Runner、IL2CPP ビルドでの確認はまだ済んでいません
- C# 9（Unity 標準）

## インストール

UPM パッケージとして取り込むのが基本です。Package Manager の
「Add package from git URL」で以下を指定します。

```
https://github.com/tyanmahou/UniDecorator.git?path=/Assets/UniDecorator
```

ローカルに clone して「Add package from disk」で `package.json` を
指定しても構いません。取り込むと `UniDecorator.Runtime` アセンブリが
自動参照され、デコレートしたいアセンブリがウィービング対象になります
（対象アセンブリは `UniDecorator.Runtime` を参照している必要があります）。

> `[AutoCatch]` や `[Log]` といった具体的なデコレータはライブラリ本体には
> 含まれていません。`Samples~/` のサンプルを自分のプロジェクトへコピーして
> 使うか、自分で定義してください。

## クイックスタート

デコレータは `DecoratorAttribute` を継承した属性クラスに、
`Decorate(InvocationContext ctx)` を定義するだけです。

```csharp
using UniDecorator;
using UnityEngine;

public sealed class LogAttribute : DecoratorAttribute
{
    public override void Decorate(InvocationContext ctx)
    {
        Debug.Log("before");
        ctx.Proceed();   // ここで元のメソッド本体が実行される
        Debug.Log("after");
    }
}
```

あとは対象メソッドに属性を付けます。

```csharp
public class TestComponent : MonoBehaviour
{
    [Log]
    void Start()
    {
        Debug.Log("body");
    }
}
// 出力: before → body → after
```

例外を飲むデコレータなら、定義はこれだけです。戻り値のあるメソッドでも
同じ定義が使えて、例外時は結果が `default` のまま返ります。

```csharp
using System;

public sealed class AutoCatchAttribute : DecoratorAttribute
{
    public override void Decorate(InvocationContext ctx)
    {
        try { ctx.Proceed(); }
        catch (Exception e) { Debug.LogException(e); }
    }
}
```

## InvocationContext の使い方

`InvocationContext` は実行時に実体化しないプレースホルダです。
ウィーバーが `Decorate` 本体を対象メソッドへ展開し、Context の使用箇所を
直接 IL に置換します。

| 書き方 | 意味 |
|---|---|
| `ctx.Proceed()` | 元のメソッド本体を、現在の引数値で呼ぶ。0回（スキップ）・複数回（リトライ）も可 |
| `ctx.Args.Count` | 引数の個数（整数定数） |
| `ctx.Args[index]` | 引数を1つ選ぶ（`ArgumentContext`）。定数インデックスなら範囲をコンパイル時に検証 |
| `ctx.Args["name"]` | 引数をパラメータ名で選ぶ |
| `foreach (var arg in ctx.Args)` | 全引数を順に回す。範囲外は起きない |
| `arg.Get<T>()` | 引数を読む。定数／名前指定なら型をコンパイル時に検証 |
| `arg.Set(value)` | 引数を書き換える。次の `Proceed()` から有効 |
| `arg.Index` / `arg.Name` | 引数の番号／パラメータ名 |
| `arg.Type` / `arg.TypeName` | 引数の宣言型／その完全名 |
| `ctx.GetResult<T>()` | 現在の結果を読む（`Proceed()` 前は `default`） |
| `ctx.SetResult(value)` | 戻り値を差し替える |
| `ctx.MethodName` | 対象メソッドの元の名前（文字列定数） |
| `ctx.DeclaringTypeName` | 対象メソッドを宣言する型の完全名 |
| `ctx.MethodFullName` | `型名.メソッド名` |

引数の入れ替えも普通に書けます。

```csharp
public override void Decorate(InvocationContext ctx)
{
    var first = ctx.Args[0];
    var second = ctx.Args["second"];
    var value = first.Get<string>();
    first.Set(second.Get<string>());
    second.Set(value);
    ctx.Proceed();
}
```

型やインデックスが対象メソッドと合わない場合
（例：`string` を返すメソッドに `ctx.SetResult(-1)` を使うデコレータを付ける）は、
実行時エラーではなくコンパイルエラーになります。

全引数を眺めたい場合は `foreach` で回せます。ウィーバーが隠しインデックスと
実引数への switch に展開するので、`object[]` は作られません。
値型引数を `object` として読む場合だけ、その時点で boxing されます。

```csharp
public override void Decorate(InvocationContext ctx)
{
    foreach (var arg in ctx.Args)
        Debug.Log(arg.Name + ": " + arg.Get<object>());
    ctx.Proceed();
}
```

変数インデックス（`ctx.Args[i]`）が範囲外の場合は
`ArgumentOutOfRangeException`、型が合わない引数を指した場合は
`InvalidCastException` になります（配列アクセスと同じ感覚です）。
`foreach` では範囲外は起きません。

### 複数デコレータ

```csharp
[Log]
[AutoCatch]
public void Foo() { }
```

Python と同じく、上に書いたものが外側になります（Log → AutoCatch → 本体）。

### 属性インスタンスのライフサイクル

属性インスタンスはメソッドごとに1個だけ生成され、static フィールドに
キャッシュされます。コンストラクタ引数と名前付きプロパティ／フィールドは
属性データからそのまま再現されます（例：`[AutoCatch(Log = false)]`）。
そのためデコレータは呼び出しをまたぐ状態を持たないでください
（ステートレス前提です）。

## サンプル

`Samples~/` にコピーして使えるサンプルデコレータがあります。

| サンプル | 内容 |
|---|---|
| `AutoCatchAttribute` | 例外を捕まえて `Debug.LogException` し、飲む。戻り値は `default`。`[AutoCatch(Log = false)]` で静かに飲む |
| `LogAttribute` | 呼び出し前にログを出す。メッセージ指定可 |
| `RetryAttribute` | 失敗したら指定回数リトライする |
| `TraceAttribute` | `ctx.MethodName` で対象メソッド名をログに出す |
| `LogArgsAttribute` | 全引数をログに出す |
| `RequirePositiveAttribute` | 引数の値を検査し、条件次第で呼び出しをスキップする |
| `UsageExample` | 上記の使い方の例 |

## 仕組み

`ILPostProcessor`（Mono.Cecil）による IL ウィービングです。
デコレートされたメソッドは、元の本体が生成メソッドへ移動し、元の
名前・シグネチャの場所には `Decorate` 本体をインライン展開したシェルが
置かれます。そのため Unity が名前で呼ぶ `Start` / `Update` 等の
メッセージ関数、仮想メソッド、再帰呼び出し（Python と同じくシェルを
経由します）まで、すべて透過的に包めます。

生成されるコードは、手書きのラッパーとほぼ同じ IL です。

```csharp
[AutoCatch]
public int Load(string slot) { /* ... */ }

// ↓ ウィービング後（イメージ）
public int Load(string slot)
{
    int result = default;
    try
    {
        result = __decorated_Load_0(slot);
    }
    catch (Exception e)
    {
        if (__decorator_Load_0_AutoCatchAttribute_1.Log)
            Debug.LogException(e);
    }
    return result;
}
```

PDB はアセンブリと一緒に読み書きし直すため、後段の Jobs / Burst 等の
ILPostProcessor チェーンは壊れません。ただしデコレートしたメソッド本体の
行番号対応は移動先メソッドに引き継がれないので、そのメソッドの
ステップ実行時の行表示は不正確になることがあります。

## 制限事項

- async / yield（イテレータ）メソッドは対象外です。例外が同期的に
  伝播しないため、付けると警告を出してスキップします。
  `Decorate` 自体も async / yield にはできません
- ジェネリックメソッド、ジェネリック型上のメソッド、struct 上のメソッドは
  対象外です（警告＋スキップ）
- `ref` / `out` 引数、`ref` 戻り値は対象外です（警告＋スキップ）
- `Decorate` は public で、`public override void Decorate(InvocationContext ctx)`
  という正確なシグネチャが必要です。合わない場合はコンパイルエラーになります
- Context や `ArgumentContext` / `ArgumentList` をヘルパーメソッドへ
  渡すことはできません。使用はすべて `Decorate` 本体の中に直接書いて
  ください（いずれも ref struct なので、保存・boxing・
  ラムダへのキャプチャもコンパイラが止めます）。扱えない形は
  ウィービングエラーで止まります
- `Decorate` 本体は対象メソッドのクラスへ展開されるため、別アセンブリに
  あるデコレータの private / protected メンバにはアクセスできません。
  その場合はメンバを public にするか、デコレータを対象と同じ
  アセンブリに定義してください（同一アセンブリ内なら private フィールド等も
  そのまま使えます）

## v1 からの移行

v2 でデコレータの書き方が変わりました（破壊的変更です）。
v1 の形1（型付き引数）／形2（bind 済み `proceed`）／形3（`object[]`）と
`DecoratorContext` は廃止され、`Decorate(InvocationContext ctx)` に
統一されています。

```csharp
// v1
public void Decorate(Action proceed) { proceed(); }
public TResult Decorate<TResult>(Func<TResult> proceed) { return proceed(); }

// v2（1定義で両方をカバー）
public override void Decorate(InvocationContext ctx) { ctx.Proceed(); }
```

## 構成

- `Runtime/` … `UniDecorator.Runtime` アセンブリ。
  ライブラリ本体は `DecoratorAttribute` 基底クラスと
  `InvocationContext` / `ArgumentList` / `ArgumentContext`
  プレースホルダだけです。具体的なデコレータは
  利用側が書くものとします
- `CodeGen/` … `Unity.UniDecorator.CodeGen` アセンブリ（Editor 専用）。
  `ILPostProcessor` の実装です。アセンブリ名は Unity の ILPP 規約
  （`Unity.` で始まり `.CodeGen` で終わると
  `Unity.CompilationPipeline.Common` が自動参照される）に従っています
- `Samples~/` … サンプルデコレータと使い方の例
- `Tests/` … ウィーバーの挙動テスト（EditMode）。前後処理、結果の差し替え、
  引数の読み書き・入れ替え、スキップ、チェーン順序、再帰、static メソッド、
  メソッド名情報、例外の捕捉と `default` 戻り値を検証します。
  Test Runner から実行できます

## AI利用について

本プロジェクトは、AIの支援を受けながら開発しています。
設計の判断と動作確認は作者が行っています。
