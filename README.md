# ChainExecutor.NetCoreApp

链式业务执行框架（.NET 基准版）。Java / Python / Go 移植版（见同目录兄弟仓库）以本制品 v2.0 的语义为基准。

把「初始化 → 校验 → 处理 → 事务」写成一条声明式调用链：任一步失败只记录错误并中断后续步骤，异常不外抛，最终由 `Execute()` / `ExecuteAsync()` 汇总成带耗时和全链路日志的结果对象。

## 引入

未发布到 NuGet。克隆本仓库后本地构建：

```bash
dotnet build ChainExecutor.NetCoreApp/ChainExecutor.NetCoreApp.csproj
```

目标框架 net8.0，仅依赖 BCL（DataAnnotations 校验内置）。

## 用法

异步写法（钩子只在异步路径运行）：

```csharp
var executor = new ChainExecutor<UserCreateModel>();
// 钩子是公共字段赋值，不是链式方法
executor.OnErrorAsync = (ctx, ex) => { logger.LogWarning(ex, "创建用户失败"); return Task.CompletedTask; };

var result = await executor
    .WithParameters(new ConcurrentDictionary<string, object> { ["operator"] = "admin" })
    .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 17 })
    .ValidateAnnotations()                       // [Required] / [Range] 等 DataAnnotation
    .ValidateModel(m => !string.IsNullOrWhiteSpace(m.Username))
    .Process(ctx =>
    {
        ctx.Data!.Username = $"【正式用户】{ctx.Data.Username}";
        ctx.Items["BusinessStep"] = "用户信息格式化完成";   // 跨步骤共享数据
    })
    .UseTransaction(ctx => repository.Save(ctx.Data!))
    .ExecuteAsync();

if (!result.IsSuccess)
    throw new CustomValidationException(result.ErrorMessage);
```

同步写法（不设置任何钩子时可用）：

```csharp
var result = new ChainExecutor<UserCreateModel>()
    .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
    .ValidateAnnotations()
    .Process(ctx => { })
    .Execute();
```

日志行格式：

```text
[2026-12-10 10:00:00.000] [MyService.CreateUser] [Process] OK | 业务逻辑处理完成
```

第二段是构造执行器时的调用方 `类.方法`（`StackTrace` 捕获）。异步方法里捕获到的是状态机的 `MoveNext`，类名仍可定位。

## API

| 方法 | 说明 |
|------|------|
| `InitData(TData)` | 装载业务模型 |
| `WithParameters(ConcurrentDictionary)` | 写入链路入参，向现有字典**合并** |
| `WithServiceProvider(IServiceProvider)` | 注入服务提供者，步骤内 `ctx.ServiceProvider` 取用 |
| `ValidateModel(Func<TData, bool>)` | 自定义规则，返回 false 即失败 |
| `ValidateAnnotations()` | 按模型上的 DataAnnotation 校验；数据为 null 时跳过 |
| `Process(Action<ChainContext>)` | 业务处理；抛 `CustomValidationException` 按自定义提示语中断 |
| `ProcessAsync(Func<ChainContext, Task>)` | 异步业务处理，返回 `Task<ChainExecutor>` 需先 await 再继续链 |
| `UseTransaction(Action<ChainContext>)` | 事务包裹，异常即记录为回滚并中断链路 |
| `OnBeforeExecuteAsync` / `OnAfterExecuteAsync` / `OnErrorAsync` | 钩子**字段**，只在 `ExecuteAsync()` 内运行；`OnAfter` 成败都跑且其异常不污染结果 |
| `Execute()` | 同步汇总；设置了任一钩子字段时抛 `InvalidOperationException` |
| `ExecuteAsync()` | 异步汇总，运行钩子 |

结果对象 `ChainExecuteResult<TData>`：`IsSuccess` / `ErrorMessage` / `Data` / `ExecuteLogs` / `ElapsedMilliseconds`。不可变，日志是快照。

## 注意事项

- 步骤在方法被调用时就即时执行，`Execute` / `ExecuteAsync` 只做汇总；`OnBeforeExecuteAsync` 因此拦不住前面已跑过的步骤，前置检查请放链首的 `ValidateModel`。
- 执行器实例**非线程安全**（只有 `Parameters` 字典是并发字典），一条链一个实例，不要复用或跨线程共享。
- 失败即短路：错误产生后所有后续步骤直接跳过，结果保留第一条错误信息。
- `UseTransaction` **不做真的事务**，只负责把异常转成链路失败；真实事务边界请写在 action 内（`DbContextTransaction` / `TransactionScope` 等）。
- 同步 `Execute()` 不运行异步钩子字段；设置了钩子又调用 `Execute()` 会显式抛异常，请改用 `ExecuteAsync()`。不做 sync-over-async。
- 失败时 `Data` 为 null；成功但未调用 `InitData` 时也为 null，不会凭空制造空对象。
- 泛型约束 `where TData : class, new()`：`Stream` / `FileStream` 不能直接当 `TData`，需要流式数据时用包装模型或把流放在链出口处打开。
- 钩子里不要再抛业务异常，`OnAfter` / `OnError` 的异常会被吞掉。
- 结果对象不暴露上下文；跨步骤 `Items` 需要在步骤内自行捕获 `ctx` 读取（Java/Python/Go 版的 `getContext()` 是移植时新增的）。

## 测试

```bash
dotnet test    # 14 个用例，钉住短路、钩子、即时执行、首错保留、日志快照等语义
```

## 许可

Apache-2.0，见 [LICENSE.txt](LICENSE.txt)。