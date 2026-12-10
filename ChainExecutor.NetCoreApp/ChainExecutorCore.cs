using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;

namespace ChainExecutor.NetCoreApp
{
    /// <summary>
    /// 步骤主动中断链路的异常：message 原样进入结果，不加「处理失败：」之类前缀。
    /// </summary>
    public class CustomValidationException : Exception
    {
        public CustomValidationException() : base() { }
        public CustomValidationException(string message) : base(message) { }
        public CustomValidationException(string message, Exception innerException) : base(message, innerException) { }
    }

    /// <summary>
    /// 链式执行结果。不可变；日志是快照，执行器后续追加步骤不影响已产出的结果。
    /// </summary>
    public class ChainExecuteResult<TData> where TData : class, new()
    {
        public bool IsSuccess { get; }
        public string ErrorMessage { get; }
        public TData? Data { get; }
        public IReadOnlyList<string> ExecuteLogs { get; }
        public long ElapsedMilliseconds { get; }

        private ChainExecuteResult(bool success, string error, TData? data, List<string> logs, long elapsed)
        {
            IsSuccess = success;
            ErrorMessage = error ?? string.Empty;
            Data = data;
            ExecuteLogs = new List<string>(logs).AsReadOnly();
            ElapsedMilliseconds = elapsed;
        }

        public static ChainExecuteResult<TData> Success(TData? data, List<string> logs, long elapsed)
            => new(true, string.Empty, data, logs, elapsed);

        public static ChainExecuteResult<TData> Fail(string error, List<string> logs, long elapsed)
            => new(false, error, null, logs, elapsed);
    }

    /// <summary>
    /// 贯穿整条链的执行上下文。除 Parameters 外均为普通集合，执行器实例非线程安全。
    /// </summary>
    public class ChainContext<TData> where TData : class, new()
    {
        public TData? Data { get; set; }
        public ConcurrentDictionary<string, object> Parameters { get; set; } = new();
        public Dictionary<string, object> Items { get; set; } = new();
        public IServiceProvider? ServiceProvider { get; set; }
        public bool HasError { get; set; }
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// 链式业务执行器：把初始化、校验、处理、事务编排成一条声明式调用链。
    /// 任一步骤失败只记录错误并中断后续步骤，异常不外抛，最终汇总成带耗时和全链路日志的结果。
    /// 实例非线程安全，一条链一个实例，用完即弃。
    /// </summary>
    public class ChainExecutor<TData> where TData : class, new()
    {
        private readonly ChainContext<TData> _ctx = new();
        private readonly List<string> _logs = new();
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly string _caller;

        // 钩子是字段赋值而非链式方法；只在 ExecuteAsync() 内运行。
        public Func<ChainContext<TData>, Task>? OnBeforeExecuteAsync;
        public Func<ChainContext<TData>, Task>? OnAfterExecuteAsync;
        public Func<ChainContext<TData>, Exception?, Task>? OnErrorAsync;

        public ChainExecutor()
        {
            var method = new StackTrace(1).GetFrame(0)?.GetMethod();
            _caller = method != null
                ? $"{method.DeclaringType?.FullName}.{method.Name}"
                : "UnknownCaller";
            Log("ChainExecutor", "链式执行器初始化完成（已捕获调用方信息）");
        }

        // ---------------------------------------------------------------- 配置

        public ChainExecutor<TData> WithServiceProvider(IServiceProvider sp)
        {
            _ctx.ServiceProvider = sp;
            return this;
        }

        /// <summary>写入链路入参，向现有字典合并（与 Java/Python/Go 版一致）。</summary>
        public ChainExecutor<TData> WithParameters(ConcurrentDictionary<string, object>? param)
        {
            if (_ctx.HasError) return this;
            if (param != null)
            {
                foreach (var kv in param)
                    _ctx.Parameters[kv.Key] = kv.Value;
            }
            Log("WithParameters", "参数初始化完成");
            return this;
        }

        // ---------------------------------------------------------------- 步骤

        public ChainExecutor<TData> InitData(TData data)
        {
            if (_ctx.HasError) return this;
            _ctx.Data = data;
            Log("InitData", "模型初始化完成");
            return this;
        }

        public ChainExecutor<TData> ValidateModel(Func<TData, bool> validate)
        {
            if (_ctx.HasError) return this;
            if (validate == null)
            {
                SetError("验证异常：validate 委托不能为 null");
                return this;
            }
            try
            {
                if (!validate(_ctx.Data!))
                    throw new CustomValidationException("模型验证不通过");
                Log("ValidateModel", "验证通过");
            }
            catch (CustomValidationException ex) { SetError(ex.Message); }
            catch (Exception ex) { SetError($"验证异常：{Detail(ex)}"); }
            return this;
        }

        public ChainExecutor<TData> ValidateAnnotations()
        {
            if (_ctx.HasError || _ctx.Data == null) return this;
            try
            {
                var context = new ValidationContext(_ctx.Data);
                var errors = new List<ValidationResult>();
                if (!Validator.TryValidateObject(_ctx.Data, context, errors, true))
                    throw new CustomValidationException(string.Join(" | ", errors.Select(x => x.ErrorMessage)));
                Log("ValidateAnnotations", "特性验证通过");
            }
            catch (CustomValidationException ex) { SetError(ex.Message); }
            catch (Exception ex) { SetError($"注解验证失败：{Detail(ex)}"); }
            return this;
        }

        public ChainExecutor<TData> Process(Action<ChainContext<TData>> action)
        {
            if (_ctx.HasError) return this;
            if (action == null)
            {
                SetError("处理失败：action 委托不能为 null");
                return this;
            }
            try
            {
                action(_ctx);
                Log("Process", "业务逻辑处理完成");
            }
            catch (CustomValidationException ex) { SetError(ex.Message); }
            catch (Exception ex) { SetError($"处理失败：{Detail(ex)}"); }
            return this;
        }

        public async Task<ChainExecutor<TData>> ProcessAsync(Func<ChainContext<TData>, Task> func)
        {
            if (_ctx.HasError) return this;
            if (func == null)
            {
                SetError("异步处理失败：func 委托不能为 null");
                return this;
            }
            try
            {
                await func(_ctx);
                Log("ProcessAsync", "异步业务处理完成");
            }
            catch (CustomValidationException ex) { SetError(ex.Message); }
            catch (Exception ex) { SetError($"异步处理失败：{Detail(ex)}"); }
            return this;
        }

        /// <summary>
        /// 事务包裹：只负责把异常转成链路失败，不实现事务本身。
        /// 真实事务边界请写在 action 内（DbContextTransaction / TransactionScope 等）。
        /// </summary>
        public ChainExecutor<TData> UseTransaction(Action<ChainContext<TData>> action)
        {
            if (_ctx.HasError) return this;
            if (action == null)
            {
                SetError("事务回滚：action 委托不能为 null");
                return this;
            }
            try
            {
                action(_ctx);
                Log("UseTransaction", "事务逻辑执行成功（自动提交）");
            }
            catch (Exception ex) { SetError($"事务回滚：{Detail(ex)}"); }
            return this;
        }

        // ---------------------------------------------------------------- 执行

        /// <summary>
        /// 同步汇总。不运行异步钩子字段；设置了任一钩子时显式抛异常，请改用 ExecuteAsync()。
        /// 不做 sync-over-async，避免有同步上下文的环境死锁。
        /// </summary>
        public ChainExecuteResult<TData> Execute()
        {
            if (OnBeforeExecuteAsync != null || OnAfterExecuteAsync != null || OnErrorAsync != null)
                throw new InvalidOperationException("同步 Execute() 不运行异步钩子；需要钩子请改用 ExecuteAsync()");

            return _ctx.HasError
                ? ChainExecuteResult<TData>.Fail(_ctx.ErrorMessage!, _logs, _stopwatch.ElapsedMilliseconds)
                : ChainExecuteResult<TData>.Success(_ctx.Data, _logs, _stopwatch.ElapsedMilliseconds);
        }

        public async Task<ChainExecuteResult<TData>> ExecuteAsync()
        {
            Exception? error = null;
            try
            {
                if (OnBeforeExecuteAsync != null)
                    await OnBeforeExecuteAsync(_ctx);

                if (_ctx.HasError)
                    throw new CustomValidationException(_ctx.ErrorMessage!);

                return ChainExecuteResult<TData>.Success(_ctx.Data, _logs, _stopwatch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                error = ex;
                // 保留第一条错误，与 Java/Python/Go 版一致
                if (!_ctx.HasError)
                    SetError(Detail(ex));
                return ChainExecuteResult<TData>.Fail(_ctx.ErrorMessage!, _logs, _stopwatch.ElapsedMilliseconds);
            }
            finally
            {
                try
                {
                    if (_ctx.HasError && OnErrorAsync != null)
                        await OnErrorAsync(_ctx, error);
                    if (OnAfterExecuteAsync != null)
                        await OnAfterExecuteAsync(_ctx);
                }
                catch { } // 钩子异常不污染业务结果，日志里已有链路信息可供排查
            }
        }

        // ---------------------------------------------------------------- 内部

        private void SetError(string msg)
        {
            _ctx.HasError = true;
            _ctx.ErrorMessage = msg;
            Log("Error", msg, false);
        }

        private void Log(string step, string msg, bool ok = true)
        {
            _logs.Add($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{_caller}] [{step}] {(ok ? "OK" : "FAIL")} | {msg}");
        }

        // 部分异常（如 NRE）没有 message，退回类型名避免日志出现空串
        private static string Detail(Exception ex)
            => !string.IsNullOrEmpty(ex.Message) ? ex.Message : ex.GetType().Name;
    }
}