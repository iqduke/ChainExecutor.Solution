using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using ChainExecutor.NetCoreApp;

namespace ChainExecutor.Test
{
    public class ChainExecutorTest
    {
        [Fact]
        public async Task AnnotationViolationFailsChainAndSkipsLaterSteps()
        {
            var processed = false;

            var result = await new ChainExecutor<UserCreateModel>()
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 17 })
                .ValidateAnnotations()
                .ValidateModel(m => !string.IsNullOrWhiteSpace(m.Username))
                .Process(ctx => processed = true)
                .UseTransaction(ctx => processed = true)
                .ExecuteAsync();

            Assert.False(result.IsSuccess);
            Assert.Equal("年龄必须≥18且≤120", result.ErrorMessage);
            Assert.False(processed);
            Assert.Null(result.Data);
            Assert.True(result.ElapsedMilliseconds >= 0);
        }

        [Fact]
        public void SuccessChainCarriesDataItemsAndLogs()
        {
            ChainContext<UserCreateModel>? captured = null;

            var result = new ChainExecutor<UserCreateModel>()
                .WithParameters(new ConcurrentDictionary<string, object> { ["operator"] = "admin" })
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .ValidateAnnotations()
                .Process(ctx =>
                {
                    captured = ctx;
                    ctx.Data!.Username = $"【正式用户】{ctx.Data.Username}";
                    ctx.Items["BusinessStep"] = "用户信息格式化完成";
                })
                .UseTransaction(ctx => ctx.Items["saved"] = true)
                .Execute();

            Assert.True(result.IsSuccess);
            Assert.Equal("【正式用户】张三", result.Data!.Username);
            Assert.Equal("admin", captured!.Parameters["operator"]);
            Assert.Equal("用户信息格式化完成", captured.Items["BusinessStep"]);
            Assert.Equal(true, captured.Items["saved"]);
            Assert.True(result.ExecuteLogs.Count >= 4);
            Assert.Contains("SuccessChainCarriesDataItemsAndLogs", result.ExecuteLogs[0]);
        }

        [Fact]
        public void TransactionFailureStopsChain()
        {
            var afterTransaction = false;

            var result = new ChainExecutor<UserCreateModel>()
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .UseTransaction(ctx => throw new InvalidOperationException("数据库连接失败"))
                .Process(ctx => afterTransaction = true)
                .Execute();

            Assert.False(result.IsSuccess);
            Assert.Equal("事务回滚：数据库连接失败", result.ErrorMessage);
            Assert.False(afterTransaction);
        }

        [Fact]
        public void ProcessCanAbortChainWithOwnMessage()
        {
            var result = new ChainExecutor<UserCreateModel>()
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .Process(ctx => throw new CustomValidationException("该用户名已被占用"))
                .Execute();

            Assert.False(result.IsSuccess);
            Assert.Equal("该用户名已被占用", result.ErrorMessage);
        }

        [Fact]
        public async Task ProcessAsyncCanAbortChainWithOwnMessage()
        {
            var executor = await new ChainExecutor<UserCreateModel>()
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .ProcessAsync(ctx => throw new CustomValidationException("异步中断"));

            var result = await executor.ExecuteAsync();

            Assert.False(result.IsSuccess);
            Assert.Equal("异步中断", result.ErrorMessage);
        }

        [Fact]
        public async Task HooksReceiveFailureAndAlwaysRunAfter()
        {
            var calls = new List<string>();
            Exception? captured = null;

            var executor = new ChainExecutor<UserCreateModel>();
            executor.OnErrorAsync = (ctx, ex) =>
            {
                captured = ex;
                calls.Add("onError");
                return Task.CompletedTask;
            };
            executor.OnAfterExecuteAsync = ctx =>
            {
                calls.Add("onAfter");
                return Task.CompletedTask;
            };

            var failed = await executor
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .ValidateModel(m => m.Age > 60)
                .ExecuteAsync();

            Assert.False(failed.IsSuccess);
            Assert.Equal(new[] { "onError", "onAfter" }, calls);
            Assert.IsType<CustomValidationException>(captured);
            Assert.Equal(failed.ErrorMessage, captured!.Message);

            calls.Clear();
            var okExecutor = new ChainExecutor<UserCreateModel>();
            okExecutor.OnErrorAsync = (ctx, ex) => { calls.Add("onError"); return Task.CompletedTask; };
            okExecutor.OnAfterExecuteAsync = ctx => { calls.Add("onAfter"); return Task.CompletedTask; };

            var ok = await okExecutor
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .ExecuteAsync();

            Assert.True(ok.IsSuccess);
            Assert.Equal(new[] { "onAfter" }, calls);
        }

        [Fact]
        public async Task HookFailureDoesNotPolluteResult()
        {
            var executor = new ChainExecutor<UserCreateModel>();
            executor.OnAfterExecuteAsync = ctx => throw new InvalidOperationException("钩子炸了");

            var result = await executor
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .ExecuteAsync();

            Assert.True(result.IsSuccess);
        }

        [Fact]
        public void NullDataSkipsAnnotationValidation()
        {
            var result = new ChainExecutor<UserCreateModel>()
                .ValidateAnnotations()
                .Process(ctx => ctx.Data = new UserCreateModel { Id = 2, Username = "李四", Age = 30 })
                .Execute();

            Assert.True(result.IsSuccess);
            Assert.Equal("李四", result.Data!.Username);
        }

        // 步骤在方法被调用时就即时执行，OnBefore 要到 ExecuteAsync 才运行，
        // 因此它拦不住前面已经跑过的步骤——本用例把这个语义钉住。
        [Fact]
        public async Task StepsRunEagerlyAndBeforeHookRunsAtExecute()
        {
            var order = new List<string>();

            var executor = new ChainExecutor<UserCreateModel>();
            executor.OnBeforeExecuteAsync = ctx =>
            {
                order.Add("before");
                throw new InvalidOperationException("鉴权失败");
            };

            var result = await executor
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .Process(ctx => order.Add("process"))
                .ExecuteAsync();

            Assert.False(result.IsSuccess);
            Assert.Equal("鉴权失败", result.ErrorMessage);
            Assert.Equal(new[] { "process", "before" }, order);
        }

        [Fact]
        public void SyncExecuteRejectsAsyncHooks()
        {
            var executor = new ChainExecutor<UserCreateModel>();
            executor.OnAfterExecuteAsync = ctx => Task.CompletedTask;

            Assert.Throws<InvalidOperationException>(() => executor.Execute());
        }

        [Fact]
        public void NullValidateDelegateFailsExplicitly()
        {
            var result = new ChainExecutor<UserCreateModel>()
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .ValidateModel(null!)
                .Execute();

            Assert.False(result.IsSuccess);
            Assert.Contains("null", result.ErrorMessage);
        }

        [Fact]
        public void WithParametersMergesIntoExisting()
        {
            ChainContext<UserCreateModel>? captured = null;

            var result = new ChainExecutor<UserCreateModel>()
                .WithParameters(new ConcurrentDictionary<string, object> { ["first"] = 1 })
                .WithParameters(new ConcurrentDictionary<string, object> { ["second"] = 2 })
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .Process(ctx => captured = ctx)
                .Execute();

            Assert.True(result.IsSuccess);
            Assert.Equal(1, captured!.Parameters["first"]);
            Assert.Equal(2, captured.Parameters["second"]);
        }

        [Fact]
        public void FirstErrorIsPreserved()
        {
            var result = new ChainExecutor<UserCreateModel>()
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 })
                .Process(ctx => throw new CustomValidationException("第一条错误"))
                .Process(ctx => throw new CustomValidationException("第二条错误"))
                .Execute();

            Assert.False(result.IsSuccess);
            Assert.Equal("第一条错误", result.ErrorMessage);
            Assert.Single(result.ExecuteLogs, l => l.Contains("FAIL"));
        }

        [Fact]
        public void ResultLogsAreSnapshot()
        {
            var executor = new ChainExecutor<UserCreateModel>()
                .InitData(new UserCreateModel { Id = 1, Username = "张三", Age = 20 });

            var first = executor.Execute();
            var second = executor.Process(ctx => { }).Execute();

            Assert.Equal(2, first.ExecuteLogs.Count);
            Assert.True(second.ExecuteLogs.Count > first.ExecuteLogs.Count);
        }

        public class UserCreateModel
        {
            public int Id { get; set; }

            [Required(ErrorMessage = "用户名不能为空")]
            public string Username { get; set; } = string.Empty;

            [Range(18, 120, ErrorMessage = "年龄必须≥18且≤120")]
            public int Age { get; set; }
        }
    }
}