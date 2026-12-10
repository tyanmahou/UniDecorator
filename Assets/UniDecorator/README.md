# UniDecorator

Unity で Python の decorator のような書き味を実現するライブラリです。
メソッドに属性を付けるだけで、例外の自動 catch、ログ、リトライといった
横断的な処理を差し込めます。

```csharp
[AutoCatch]
public void Save(string slot, int version) { /* 例外はログされて飲まれる */ }

[Log]
public void Start() { /* Unity のメッセージ関数にもそのまま付けられる */ }
```

## 特徴

- **属性を付けるだけ**。デコレータ自体は普通の C# の属性クラスとして書けます。
  デコレータごとにウィーバー（IL 後処理）を書く必要はありません
- **Python の decorator と同じモデル**。デコレータは「元の関数（`proceed`）を
  受け取って、好きなタイミングで呼んで、結果を返す」ラッパーとして書きます。
  複数付けた場合は上に書いたものが外側になります
- **実行時リフレクションなし**。デコレータの選択、ジェネリックの具体化、
  属性インスタンスの生成はすべてコンパイル時（IL ウィービング時）に解決され、
  生成される IL は通常の `newobj` / `callvirt` / `ldftn` だけになります
- **IL2CPP でも動作**。ウィービングは IL2CPP 変換より前に行われるため、
  AOT ビルドでもそのまま使えます。リフレクション前提の実装でありがちな
  ストリッピング問題もありません
- **依存パッケージなし**。Runtime は UnityEngine のみに依存します
  （CodeGen 側の `Unity.CompilationPipeline.Common` と Mono.Cecil は
  Unity Editor に同梱されているものを使います）

## 動作環境

- Unity 2022.3 以降（Unity 6000.3 で動作確認済み）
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

デコレータは `DecoratorAttribute` を継承した属性クラスに、`Decorate` という
名前の public メソッドを定義するだけです。

```csharp
using System;
using UniDecorator;
using UnityEngine;

public sealed class LogAttribute : DecoratorAttribute
{
    public void Decorate(Action proceed)
    {
        Debug.Log("before");
        proceed();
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

`proceed` は元のメソッド本体を呼ぶデリゲートです。引数は bind 済みなので、
デコレータ側は引数の個数や型を気にする必要がありません（形2、後述）。

例外を飲むデコレータなら、定義はこれだけです。

```csharp
public sealed class AutoCatchAttribute : DecoratorAttribute
{
    public void Decorate(Action proceed)
    {
        try { proceed(); }
        catch (Exception e) { Debug.LogException(e); }
    }
}
```

## デコレータの書き方

ウィーバーは対象メソッドのシグネチャに合う `Decorate` オーバーロードを
自動で選びます。優先順位は **形1 → 形2 → 形3** です。
合うオーバーロードが無い場合はコンパイルエラーになります。

なお `Decorate` は必ず **public** にしてください。生成されるラッパーは
対象メソッドのクラス側に置かれ、属性クラスの外から呼ぶためです
（public でない `Decorate` しか無い場合はその旨のエラーになります）。

### 形1：引数も型付きで受け取る（boxing なし）

```csharp
public TResult Decorate<T1, TResult>(Func<T1, TResult> proceed, T1 arg)
{
    return proceed(arg);
}
```

引数の個数ごとに対応するオーバーロードを書きます。具体型のオーバーロード
（例：`int Decorate(Func<int> proceed)`）も使えます。引数の値を検査・変換
したいデコレータ向けで、boxing もクロージャ生成もありません。

### 形2：戻り値だけ型付き、引数は proceed に bind 済み

```csharp
public void    Decorate(Action proceed) { /* ... */ }
public TResult Decorate<TResult>(Func<TResult> proceed) { /* ... */ }
```

引数を一切触らないデコレータはこの2定義で、引数が何であれ全メソッドを
カバーできます。サンプルの `[AutoCatch]` と `[Log]` はこの形です。
代償として、引数を保持するクロージャとデリゲートが呼び出しごとに
生成されます。

### 形3：object 共通版（Python の `*args` 相当）

```csharp
public object Decorate(Func<object[], object> proceed, object[] args) { /* ... */ }
```

何にでも合う最終手段です。引数の値を動的に眺めたいデコレータ向けで、
値型は boxing されます。戻り値が値型のメソッドで `null` を返すと、
ウィーバーが `default` に読み替えます（Python の `None` 相当の扱い）。

### 対象メソッドの情報（DecoratorContext）

どの形でも、最後の引数に `DecoratorContext` を追加できます。対象メソッドの
情報がコンパイル時に文字列定数として埋め込まれるので、リフレクションは
発生しません。

```csharp
public void Decorate(Action proceed, DecoratorContext context)
{
    Debug.Log(context.MethodName); // 例: "Start"
    proceed();
}
```

`DecoratorContext` には `MethodName` / `DeclaringTypeName` / `FullName`
（`型名.メソッド名`）が入ります。`proceed.Method.Name` は本体の移動先の
生成メソッド（`__decorated_Start_0` のような名前）を指すので、元の
メソッド名が欲しい場合はこちらを使ってください。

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

| サンプル | 形 | 内容 |
|---|---|---|
| `AutoCatchAttribute` | 形2 | 例外を捕まえて `Debug.LogException` し、飲む。`[AutoCatch(Log = false)]` で静かに飲む |
| `LogAttribute` | 形2 | 呼び出し前にログを出す。メッセージ指定可 |
| `RetryAttribute` | 形2 | 失敗したら指定回数リトライする |
| `LogArgsAttribute` | 形3 | 引数をまとめてログに出す |
| `RequirePositiveAttribute` | 形1 | 引数の値を検査する例 |
| `UsageExample` | — | 上記の使い方と `DecoratorContext` の例 |

## 仕組み

`ILPostProcessor`（Mono.Cecil）による IL ウィービングです。
デコレートされたメソッドは、元の本体が生成メソッドへ移動し、元の
名前・シグネチャの場所にはデコレータを呼ぶラッパーが置かれます。
そのため Unity が名前で呼ぶ `Start` / `Update` 等のメッセージ関数、
仮想メソッド、再帰呼び出し（Python と同じくラッパーを経由します）まで
すべて透過的に包めます。

呼び出しは通常の直接呼び出しとして生成されるため、ランタイム／IL2CPP が
小さい `Decorate` をインライン化することはありますが、保証はしません。
`proceed` デリゲート経由の呼び出しが残る点が、完全な IL スプライシング
（テンプレート展開）との違いです。

PDB はアセンブリと一緒に読み書きし直すため、後段の Jobs / Burst 等の
ILPostProcessor チェーンは壊れません。ただしデコレートしたメソッド本体の
行番号対応は移動先メソッドに引き継がれないので、そのメソッドの
ステップ実行時の行表示は不正確になることがあります。

## 制限事項

- async / yield（イテレータ）メソッドは対象外です。例外が同期的に
  伝播しないため、付けると警告を出してスキップします
- ジェネリックメソッド、ジェネリック型上のメソッド、struct 上のメソッドは
  対象外です（警告＋スキップ）
- `ref` / `out` 引数は対象外です（警告＋スキップ）
- 合う `Decorate` オーバーロードが無い場合はコンパイルエラーになります
- 形2は呼び出しごとにクロージャ＋デリゲートを生成します。
  毎フレーム呼ばれるメソッドに付ける場合は形1を検討してください

## 構成

- `Runtime/` … `UniDecorator.Runtime` アセンブリ。
  ライブラリ本体は `DecoratorAttribute` 基底クラスと `DecoratorContext`
  だけです。具体的なデコレータは利用側が書くものとします
- `CodeGen/` … `Unity.UniDecorator.CodeGen` アセンブリ（Editor 専用）。
  `ILPostProcessor` の実装です。アセンブリ名は Unity の ILPP 規約
  （`Unity.` で始まり `.CodeGen` で終わると
  `Unity.CompilationPipeline.Common` が自動参照される）に従っています
- `Samples~/` … サンプルデコレータと使い方の例
- `Tests/` … ウィーバーの挙動テスト（EditMode）。形1／形2／形3、
  チェーン順序、再帰、static メソッド、`DecoratorContext`、
  例外の伝播／捕捉を検証します。Test Runner から実行できます

## AI利用について

本プロジェクトは、AIの支援を受けながら開発しています。
設計の判断と動作確認は作者が行っています。
