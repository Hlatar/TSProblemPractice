using commivoy;
using commivoy_app.Data;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace commivoy_app
{
    public partial class MainWindow : Window
    {
        private CancellationTokenSource _cts;
        private double[,] _coords;
        private readonly List<GenerationInfo> _history = new List<GenerationInfo>();
        private int[] _lastOrder;
        private int _maxGenerations = 1;
        private readonly string _logFilePath = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cluster_run.log");

        // Состояние текущей задачи для сохранения и продолжения (Задание 3)
        private readonly CheckpointService _checkpoints = new CheckpointService();
        private int[][] _currentPop;
        private double[] _currentFit;
        private int _currentGen = 0;
        private int _currentMasterSeed = 42;

        public MainWindow()
        {
            InitializeComponent();
            LbIps.Items.Add("http://localhost:5001");
            LbIps.Items.Add("http://localhost:5002");

            int cores = Environment.ProcessorCount;
            TbThreads.Text = cores.ToString();
            TbThreads.ToolTip = $"На этом компьютере доступно логических ядер: {cores}";
            TbSeed.ToolTip = "Единый Master Seed для всей распределённой задачи.";

            CanvasMap.SizeChanged += (s, e) => RedrawAll();
            CanvasChart.SizeChanged += (s, e) => DrawChart();
            Loaded += MainWindow_Loaded;
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                _checkpoints.EnsureDatabaseCreated();
                await RefreshSavedTasksListAsync();
            }
            catch (Exception ex)
            {
                WriteLog($"[DB INIT ERROR] {ex.Message}");
                MessageBox.Show($"Ошибка инициализации БД: {ex.Message}", "База данных", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task RefreshSavedTasksListAsync(string selectName = null)
        {
            var names = await _checkpoints.GetSavedTaskNamesAsync();
            CbSavedTasks.ItemsSource = names;

            if (!string.IsNullOrEmpty(selectName) && names.Contains(selectName))
                CbSavedTasks.SelectedItem = selectName;
            else if (names.Count > 0)
                CbSavedTasks.SelectedIndex = 0;
        }

        private void WriteLog(string message)
        {
            try
            {
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
                File.AppendAllText(_logFilePath, line);
            }
            catch { /* Игнорируем ошибки блокировки файла лога */ }
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            _cts?.Cancel();
            WriteLog("Пользователь нажал кнопку Остановить.");
            TbStatus.Text = "Остановка вычислений... Сохранение достигнутого результата.";
        }

        private void BtnAddIp_Click(object sender, RoutedEventArgs e)
        {
            string ip = TbNewIp.Text.Trim();
            if (!string.IsNullOrEmpty(ip) && !LbIps.Items.Contains(ip))
                LbIps.Items.Add(ip);
        }

        private void BtnRemoveIp_Click(object sender, RoutedEventArgs e)
        {
            if (LbIps.SelectedItem != null)
                LbIps.Items.Remove(LbIps.SelectedItem);
            else
                MessageBox.Show("Выберите сервис из списка, чтобы удалить его.", "Внимание", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void LbIps_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (LbIps.SelectedItem != null)
            {
                string text = (LbIps.SelectedItem is ListBoxItem item) ? item.Content.ToString() : LbIps.SelectedItem.ToString();
                TbNewIp.Text = text;
                LbIps.Items.Remove(LbIps.SelectedItem);
                TbNewIp.Focus();
                TbNewIp.CaretIndex = TbNewIp.Text.Length;
            }
        }

        private async void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            await RunEvolutionAsync(resumeFromCurrent: false);
        }

        private async void BtnContinue_Click(object sender, RoutedEventArgs e)
        {
            if (_coords == null || _currentPop == null || _currentFit == null)
            {
                MessageBox.Show("Нет остановленной или загруженной задачи для продолжения.");
                return;
            }

            await RunEvolutionAsync(resumeFromCurrent: true);
        }

        private async Task RunEvolutionAsync(bool resumeFromCurrent)
        {
            if (!TryReadParams(out int n, out int popSize, out int gens, out int threads, out double pm, out int? seed))
                return;

            if (resumeFromCurrent)
            {
                n = _coords.GetLength(0);
                popSize = _currentPop.Length;
                TbCities.Text = n.ToString();
                TbPop.Text = popSize.ToString();
                TbSeed.Text = _currentMasterSeed.ToString();

                if (_currentGen >= gens)
                {
                    MessageBox.Show(
                        $"Задача уже находится на поколении {_currentGen} из {gens}.\nУвеличьте поле «Число поколений», чтобы продолжить расчёт.",
                        "Продолжение невозможно",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }
            }

            var configuredIps = GetActiveIpList();
            if (configuredIps.Count == 0)
            {
                MessageBox.Show("Добавьте хотя бы один IP-адрес сервиса!");
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

            SetUiBusy(true);

            WriteLog(resumeFromCurrent
                ? $"=== ПРОДОЛЖЕНИЕ ЗАДАЧИ С ПОКОЛЕНИЯ {_currentGen} ==="
                : "=== ЗАПУСК НОВОЙ РАСПРЕДЕЛЁННОЙ ЗАДАЧИ ===");
            TbStatus.Text = "Проверка подключения к сервисам (Ping)...";

            // 1. Живая проверка коннекта ко всем IP
            var aliveIps = new List<string>();
            foreach (var ip in configuredIps)
            {
                try
                {
                    using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    pingCts.CancelAfter(1500);
                    var pingResp = await client.GetAsync($"{ip}/api/Ga/ping", pingCts.Token);
                    if (pingResp.IsSuccessStatusCode)
                    {
                        aliveIps.Add(ip);
                        WriteLog($"[CONNECT OK] Сервис {ip} доступен.");
                    }
                    else
                    {
                        WriteLog($"[CONNECT FAIL] Сервис {ip} вернул код {pingResp.StatusCode}.");
                    }
                }
                catch (Exception ex)
                {
                    WriteLog($"[CONNECT FAIL] Сервис {ip} недоступен: {ex.Message}");
                }
            }

            if (aliveIps.Count == 0)
            {
                TbStatus.Text = "Ошибка: ни один сервис не ответил на Ping.";
                WriteLog("[ABORT] Нет доступных серверов для запуска.");
                SetUiBusy(false);
                return;
            }

            // 2. Подготовка координат, матрицы и популяции (с нуля или с сохранённой точки)
            string taskId = Guid.NewGuid().ToString("N");
            var gen = new MatrixGenerator();
            int masterSeed;
            int[][] pop;
            double[] fit;
            int startGen;

            if (resumeFromCurrent)
            {
                masterSeed = _currentMasterSeed;
                pop = _currentPop;
                fit = _currentFit;
                startGen = _currentGen;
                _history.RemoveAll(h => h.Generation >= startGen);
            }
            else
            {
                masterSeed = seed ?? Environment.TickCount;
                _currentMasterSeed = masterSeed;
                _coords = gen.GenerateCoords(n, masterSeed);

                double[,] dInit = gen.GenerateMatrix(_coords, n);
                pop = GeneticSolver.CreateInitialPopulation(n, popSize, masterSeed);
                fit = new double[popSize];
                for (int i = 0; i < popSize; i++)
                    fit[i] = GeneticSolver.PathLength(pop[i], dInit);

                _currentPop = pop;
                _currentFit = fit;
                _currentGen = 0;
                startGen = 0;

                _history.Clear();
                _lastOrder = null;
                CanvasChart.Children.Clear();
                DrawCities();
            }

            double[,] d = gen.GenerateMatrix(_coords, n);
            double[][] matrixToSend = new double[n][];
            for (int i = 0; i < n; i++)
            {
                matrixToSend[i] = new double[n];
                for (int j = 0; j < n; j++) matrixToSend[i][j] = d[i, j];
            }

            WriteLog($"Параметры: TaskId={taskId}, Cities={n}, Pop={popSize}, StartGen={startGen}, Gens={gens}, MasterSeed={masterSeed}, Nodes={aliveIps.Count}");

            _maxGenerations = gens;

            // Инициализируем текущий лучший маршрут
            int initBestIdx = 0;
            for (int i = 1; i < popSize; i++)
                if (fit[i] < fit[initBestIdx]) initBestIdx = i;

            int[] bestOrder = (int[])pop[initBestIdx].Clone();
            double bestLen = fit[initBestIdx];
            _lastOrder = bestOrder;

            const int eliteCount = 2;

            var initializedNodes = new HashSet<string>();
            var swTotal = Stopwatch.StartNew();
            var uiRedrawWatch = Stopwatch.StartNew();

            TbStatus.Text = $"Подключено узлов: {aliveIps.Count}/{configuredIps.Count}. Старт с поколения {startGen}...";

            try
            {
                // 3. Пошаговая эволюция с поколения startGen до gens
                for (int g = startGen; g < gens; g++)
                {
                    if (token.IsCancellationRequested) break;

                    // Находим лучшую особь текущего поколения
                    int bi = 0;
                    for (int i = 1; i < popSize; i++)
                        if (fit[i] < fit[bi]) bi = i;

                    if (fit[bi] < bestLen)
                    {
                        bestLen = fit[bi];
                        bestOrder = (int[])pop[bi].Clone();
                        _lastOrder = bestOrder;
                        WriteLog($"[NEW BEST] Gen={g}, Length={bestLen:F2}");
                    }

                    var genInfo = new GenerationInfo
                    {
                        Generation = g,
                        BestLength = bestLen,
                        AvgLength = fit.Average(),
                        BestOrder = (int[])bestOrder.Clone()
                    };
                    _history.Add(genInfo);

                    // Обновляем графику в реальном времени (не чаще 20 раз/сек, чтобы не тормозить UI)
                    if (uiRedrawWatch.ElapsedMilliseconds >= 50 || g == gens - 1)
                    {
                        TbStatus.Text = $"Узлов: {aliveIps.Count} | Поколение {g + 1}/{gens} | Лучшая: {bestLen:F2}";
                        TbBest.Text = $"Лучшая длина: {bestLen:F2}";
                        TbOrder.Text = "Маршрут: " + string.Join(" → ", bestOrder);
                        DrawRoute(bestOrder);
                        DrawChart();
                        uiRedrawWatch.Restart();
                    }

                    // Сортируем индексы и переносим элиту
                    var sortedIdx = Enumerable.Range(0, popSize).OrderBy(i => fit[i]).ToList();
                    int elites = Math.Min(eliteCount, sortedIdx.Count);

                    var nextPop = new int[popSize][];
                    var nextFit = new double[popSize];
                    for (int k = 0; k < elites; k++)
                    {
                        nextPop[k] = (int[])pop[sortedIdx[k]].Clone();
                        nextFit[k] = fit[sortedIdx[k]];
                    }

                    // Нарезаем диапазон потомков [elites .. popSize) между живыми серверами
                    int totalWork = popSize - elites;
                    int nodeCount = aliveIps.Count;
                    int threadsPerNode = Math.Max(1, threads / nodeCount);

                    var sliceTasks = new List<Task<(string ip, int start, int end, SliceTaskResult res, Exception err)>>();

                    for (int k = 0; k < nodeCount; k++)
                    {
                        int startIdx = elites + (totalWork * k) / nodeCount;
                        int endIdx = elites + (totalWork * (k + 1)) / nodeCount;
                        if (startIdx >= endIdx) continue;

                        string targetIp = aliveIps[k];
                        bool needsMatrix = !initializedNodes.Contains(targetIp);

                        var req = new SliceTaskRequest
                        {
                            TaskId = taskId,
                            Distances = needsMatrix ? matrixToSend : null,
                            Population = pop,
                            Fitness = fit,
                            MasterSeed = masterSeed,
                            Generation = g,
                            StartIndex = startIdx,
                            EndIndex = endIdx,
                            MutationProb = pm,
                            Threads = threadsPerNode
                        };

                        sliceTasks.Add(SendSliceWithRetryAsync(client, targetIp, req, matrixToSend, initializedNodes, token));
                    }

                    var sliceResponses = await Task.WhenAll(sliceTasks);

                    if (token.IsCancellationRequested) break;

                    // Собираем результаты срезов и обрабатываем возможную поломку узла (Failover)
                    foreach (var item in sliceResponses)
                    {
                        if (item.err == null && item.res != null)
                        {
                            for (int idx = 0; idx < item.res.Offspring.Length; idx++)
                            {
                                nextPop[item.start + idx] = item.res.Offspring[idx];
                                nextFit[item.start + idx] = item.res.OffspringFitness[idx];
                            }
                        }
                        else if (!token.IsCancellationRequested)
                        {
                            WriteLog($"[NODE FAILURE] Узел {item.ip} отказал на поколении {g} (срез [{item.start}..{item.end})): {item.err?.Message}");
                            aliveIps.Remove(item.ip);
                            initializedNodes.Remove(item.ip);

                            if (aliveIps.Count > 0)
                            {
                                string backupIp = aliveIps[0];
                                WriteLog($"[FAILOVER] Перенос среза [{item.start}..{item.end}) на резервный узел {backupIp}");

                                var fallbackReq = new SliceTaskRequest
                                {
                                    TaskId = taskId,
                                    Distances = !initializedNodes.Contains(backupIp) ? matrixToSend : null,
                                    Population = pop,
                                    Fitness = fit,
                                    MasterSeed = masterSeed,
                                    Generation = g,
                                    StartIndex = item.start,
                                    EndIndex = item.end,
                                    MutationProb = pm,
                                    Threads = threads
                                };

                                var backup = await SendSliceWithRetryAsync(client, backupIp, fallbackReq, matrixToSend, initializedNodes, token);
                                if (backup.err == null && backup.res != null)
                                {
                                    for (int idx = 0; idx < backup.res.Offspring.Length; idx++)
                                    {
                                        nextPop[item.start + idx] = backup.res.Offspring[idx];
                                        nextFit[item.start + idx] = backup.res.OffspringFitness[idx];
                                    }
                                }
                                else
                                {
                                    throw new Exception("Все узлы кластера отказали во время переключения (Failover).");
                                }
                            }
                            else
                            {
                                throw new Exception("Не осталось ни одного активного сервера для продолжения.");
                            }
                        }
                    }

                    pop = nextPop;
                    fit = nextFit;

                    // Фиксируем целостное состояние после завершённого поколения
                    _currentPop = pop;
                    _currentFit = fit;
                    _currentGen = g + 1;
                }

                swTotal.Stop();

                if (token.IsCancellationRequested)
                {
                    TbStatus.Text = $"Остановлено на поколении {_currentGen}/{gens} за {swTotal.ElapsedMilliseconds} мс. Лучшая: {bestLen:F2}";
                    WriteLog($"[STOPPED] Выполнение прервано пользователем на поколении {_currentGen}. Достигнутая длина: {bestLen:F2}");
                }
                else
                {
                    TbStatus.Text = $"Готово за {swTotal.ElapsedMilliseconds} мс (Поколений: {_currentGen}/{gens}, Узлов: {aliveIps.Count}, Seed: {masterSeed})";
                    WriteLog($"[COMPLETED] Задача завершена за {swTotal.ElapsedMilliseconds} мс. Итоговая длина: {bestLen:F2}");
                }

                if (bestOrder != null)
                {
                    TbBest.Text = $"Лучшая длина: {bestLen:F2}";
                    TbOrder.Text = "Маршрут: " + string.Join(" → ", bestOrder);
                    DrawRoute(bestOrder);
                    DrawChart();
                }
            }
            catch (OperationCanceledException)
            {
                TbStatus.Text = $"Остановлено пользователем на поколении {_currentGen}/{gens}";
            }
            catch (Exception ex)
            {
                WriteLog($"[CRITICAL ERROR] {ex.Message}");
                TbStatus.Text = $"Сбой кластера (поколение {_currentGen}): {ex.Message}";
                MessageBox.Show($"Произошёл сбой: {ex.Message}\n\nДостигнутый к моменту сбоя маршрут сохранён на экране.\nПодробности в файле: {_logFilePath}",
                    "Отчёт об ошибке", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                SetUiBusy(false);
            }
        }

        private void SetUiBusy(bool busy)
        {
            bool hasState = _coords != null && _currentPop != null && _currentFit != null;

            BtnStart.IsEnabled = !busy;
            BtnContinue.IsEnabled = !busy && hasState;
            BtnStop.IsEnabled = busy;
            BtnBench.IsEnabled = !busy;
            BtnSaveDb.IsEnabled = !busy && hasState;
            BtnLoadDb.IsEnabled = !busy;
            BtnDeleteDb.IsEnabled = !busy;
        }

        // ============================================================
        //  База данных: сохранение, загрузка и удаление (Задание 3)
        // ============================================================
        private async void BtnSaveDb_Click(object sender, RoutedEventArgs e)
        {
            if (_coords == null || _currentPop == null || _currentFit == null)
            {
                MessageBox.Show("Нет активного состояния для сохранения. Сначала запустите расчёт.");
                return;
            }

            if (!TryReadParams(out _, out _, out int gens, out _, out double pm, out _))
                return;

            string taskName = TbTaskName.Text.Trim();
            if (string.IsNullOrWhiteSpace(taskName))
            {
                MessageBox.Show("Введите имя задачи в поле «Имя задачи».", "Сохранение", MessageBoxButton.OK, MessageBoxImage.Information);
                TbTaskName.Focus();
                return;
            }

            try
            {
                SetUiBusy(true);
                TbStatus.Text = $"Сохранение задачи «{taskName}» в БД...";

                await _checkpoints.SaveCheckpointAsync(
                    name: taskName,
                    coords: _coords,
                    population: _currentPop,
                    fitness: _currentFit,
                    history: _history,
                    currentGeneration: _currentGen,
                    maxGenerations: gens,
                    mutationProb: pm,
                    masterSeed: _currentMasterSeed);

                await RefreshSavedTasksListAsync(selectName: taskName);
                WriteLog($"[DB SAVE] Задача '{taskName}' сохранена (Поколение {_currentGen}/{gens}).");
                TbStatus.Text = $"Сохранено в БД: «{taskName}» (поколение {_currentGen}/{gens})";
            }
            catch (Exception ex)
            {
                WriteLog($"[DB SAVE ERROR] {ex.Message}");
                MessageBox.Show($"Ошибка сохранения в БД: {ex.Message}", "Ошибка БД", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetUiBusy(false);
            }
        }

        private async void BtnLoadDb_Click(object sender, RoutedEventArgs e)
        {
            if (CbSavedTasks.SelectedItem is not string taskName)
            {
                MessageBox.Show("Выберите сохранённую задачу из списка.", "Загрузка", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                SetUiBusy(true);
                TbStatus.Text = $"Загрузка задачи «{taskName}» из БД...";

                var loaded = await _checkpoints.LoadCheckpointAsync(taskName);
                if (loaded == null)
                {
                    MessageBox.Show("Задача не найдена в базе данных.");
                    await RefreshSavedTasksListAsync();
                    return;
                }

                _coords = loaded.Coords;
                _currentPop = loaded.Population;
                _currentFit = loaded.Fitness;
                _currentGen = loaded.Meta.CurrentGeneration;
                _currentMasterSeed = loaded.Meta.MasterSeed;
                _maxGenerations = loaded.Meta.MaxGenerations;

                _history.Clear();
                _history.AddRange(loaded.History);

                // Восстанавливаем поля параметров в UI
                TbCities.Text = _coords.GetLength(0).ToString();
                TbPop.Text = _currentPop.Length.ToString();
                TbGens.Text = loaded.Meta.MaxGenerations.ToString();
                TbMut.Text = loaded.Meta.MutationProb.ToString(CultureInfo.InvariantCulture);
                TbSeed.Text = loaded.Meta.MasterSeed.ToString();
                TbTaskName.Text = loaded.Meta.Name;

                // Находим лучший маршрут в загруженной популяции и отрисовываем
                int bi = 0;
                for (int i = 1; i < _currentFit.Length; i++)
                    if (_currentFit[i] < _currentFit[bi]) bi = i;

                _lastOrder = (int[])_currentPop[bi].Clone();
                double bestLen = _currentFit[bi];

                TbBest.Text = $"Лучшая длина: {bestLen:F2}";
                TbOrder.Text = "Маршрут: " + string.Join(" → ", _lastOrder);
                DrawRoute(_lastOrder);
                DrawChart();

                WriteLog($"[DB LOAD] Загружена задача '{taskName}' (Поколение {_currentGen}/{_maxGenerations}, Лучшая={bestLen:F2}).");
                TbStatus.Text = $"Загружено «{taskName}»: поколение {_currentGen}/{_maxGenerations}. Нажмите «Продолжить».";
            }
            catch (Exception ex)
            {
                WriteLog($"[DB LOAD ERROR] {ex.Message}");
                MessageBox.Show($"Ошибка загрузки из БД: {ex.Message}", "Ошибка БД", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SetUiBusy(false);
            }
        }

        private async void BtnDeleteDb_Click(object sender, RoutedEventArgs e)
        {
            if (CbSavedTasks.SelectedItem is not string taskName)
                return;

            var confirm = MessageBox.Show(
                $"Удалить сохранённую задачу «{taskName}» из базы данных?",
                "Подтверждение",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (confirm != MessageBoxResult.Yes)
                return;

            try
            {
                await _checkpoints.DeleteCheckpointAsync(taskName);
                await RefreshSavedTasksListAsync();
                WriteLog($"[DB DELETE] Удалена задача '{taskName}'.");
                TbStatus.Text = $"Задача «{taskName}» удалена из БД.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка удаления: {ex.Message}", "Ошибка БД", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task<(string ip, int start, int end, SliceTaskResult res, Exception err)> SendSliceWithRetryAsync(
            HttpClient client,
            string ip,
            SliceTaskRequest req,
            double[][] fullMatrix,
            HashSet<string> initializedNodes,
            CancellationToken token)
        {
            try
            {
                var response = await client.PostAsJsonAsync($"{ip}/api/Ga/evolve-slice", req, token);

                // Если сервер потерял кэш (например, перезапускался), досылаем матрицу
                if (response.StatusCode == HttpStatusCode.Conflict)
                {
                    req.Distances = fullMatrix;
                    response = await client.PostAsJsonAsync($"{ip}/api/Ga/evolve-slice", req, token);
                }

                if (!response.IsSuccessStatusCode)
                {
                    string errorBody = await response.Content.ReadAsStringAsync(token);
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.StatusCode}): {errorBody}");
                }
                initializedNodes.Add(ip);

                var result = await response.Content.ReadFromJsonAsync<SliceTaskResult>(cancellationToken: token);
                return (ip, req.StartIndex, req.EndIndex, result, null);
            }
            catch (Exception ex)
            {
                return (ip, req.StartIndex, req.EndIndex, null, ex);
            }
        }

        private List<string> GetActiveIpList()
        {
            var list = new List<string>();
            foreach (var item in LbIps.Items)
            {
                string ip = (item is ListBoxItem lbi) ? lbi.Content.ToString() : item.ToString();
                if (!string.IsNullOrWhiteSpace(ip)) list.Add(ip.TrimEnd('/'));
            }
            return list;
        }

        // ============================================================
        //  Эталонный замер локально (1 поток vs N потоков)
        // ============================================================
        private async void BtnBench_Click(object sender, RoutedEventArgs e)
        {
            if (!TryReadParams(out int n, out int pop, out int gens, out int threads, out double pm, out int? seed))
                return;

            int fixedSeed = seed ?? 42;
            var gen = new MatrixGenerator();
            _coords = gen.GenerateCoords(n, fixedSeed);
            double[,] d = gen.GenerateMatrix(_coords, n);

            TbBenchResult.Text = "Идёт замер...";
            SetUiBusy(true);
            BtnStop.IsEnabled = false;

            var result = await Task.Run(() =>
            {
                var s1 = new GeneticSolver(d, fixedSeed)
                {
                    PopulationSize = pop,
                    MutationProb = pm,
                    MaxGenerations = gens,
                    Threads = 1,
                    EliteCount = 2
                };
                var sw1 = Stopwatch.StartNew();
                var r1 = s1.Solve(CancellationToken.None);
                sw1.Stop();

                var s2 = new GeneticSolver(d, fixedSeed)
                {
                    PopulationSize = pop,
                    MutationProb = pm,
                    MaxGenerations = gens,
                    Threads = threads,
                    EliteCount = 2
                };
                var sw2 = Stopwatch.StartNew();
                var r2 = s2.Solve(CancellationToken.None);
                sw2.Stop();

                return (sw1.ElapsedMilliseconds, sw2.ElapsedMilliseconds, r1.length, r2.length);
            });

            double speedup = (double)result.Item1 / Math.Max(1, result.Item2);

            TbBenchResult.Text =
                $"Ядер: {Environment.ProcessorCount}\n" +
                $"Master Seed: {fixedSeed}\n" +
                $"──────────────\n" +
                $"1 поток : {result.Item1,6} мс, len = {result.Item3:F2}\n" +
                $"{threads} пот.  : {result.Item2,6} мс, len = {result.Item4:F2}\n" +
                $"Ускорение: {speedup:F2}x\n" +
                $"Совпадение: {(Math.Abs(result.Item3 - result.Item4) < 1e-6 ? "100% ДА" : "НЕТ")}";

            TbStatus.Text = "Локальный замер завершён";
            SetUiBusy(false);
        }

        private bool TryReadParams(out int n, out int pop, out int gens, out int threads, out double pm, out int? seed)
        {
            n = pop = gens = threads = 0;
            pm = 0;
            seed = null;
            int cores = Environment.ProcessorCount;

            try
            {
                n = int.Parse(TbCities.Text);
                pop = int.Parse(TbPop.Text);
                gens = int.Parse(TbGens.Text);
                threads = int.Parse(TbThreads.Text);
                pm = double.Parse(TbMut.Text, CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(TbSeed.Text))
                    seed = int.Parse(TbSeed.Text);
            }
            catch
            {
                MessageBox.Show("Проверь параметры — где-то не число.");
                return false;
            }

            if (n < 2) { MessageBox.Show("Городов должно быть ≥ 2"); return false; }
            if (pop < 4) { MessageBox.Show("Популяция должна быть ≥ 4"); return false; }
            if (gens < 1) { MessageBox.Show("Поколений должно быть ≥ 1"); return false; }
            if (pm < 0 || pm > 1) { MessageBox.Show("Вероятность мутации — от 0 до 1"); return false; }

            if (threads < 1) { threads = 1; TbThreads.Text = "1"; }
            if (threads > cores)
            {
                threads = cores;
                TbThreads.Text = cores.ToString();
            }
            return true;
        }

        // ============================================================
        //  Отрисовка карты и графика
        // ============================================================
        private void DrawCities()
        {
            CanvasMap.Children.Clear();
            if (_coords == null) return;
            var (sx, sy, ox, oy) = GetMapTransform();

            for (int i = 0; i < _coords.GetLength(0); i++)
            {
                double x = ox + _coords[i, 0] * sx;
                double y = oy + _coords[i, 1] * sy;

                var dot = new Ellipse { Width = 12, Height = 12, Fill = Brushes.Red, Stroke = Brushes.DarkRed, StrokeThickness = 1 };
                Canvas.SetLeft(dot, x - 6);
                Canvas.SetTop(dot, y - 6);
                CanvasMap.Children.Add(dot);

                var label = new TextBlock { Text = i.ToString(), FontWeight = FontWeights.Bold, Foreground = Brushes.Black };
                Canvas.SetLeft(label, x + 8);
                Canvas.SetTop(label, y - 8);
                CanvasMap.Children.Add(label);
            }
        }

        private void DrawRoute(int[] order)
        {
            if (_coords == null || order == null) return;
            DrawCities();
            var (sx, sy, ox, oy) = GetMapTransform();

            var poly = new Polyline { Stroke = Brushes.RoyalBlue, StrokeThickness = 2 };
            foreach (int c in order)
                poly.Points.Add(new Point(ox + _coords[c, 0] * sx, oy + _coords[c, 1] * sy));
            poly.Points.Add(new Point(ox + _coords[order[0], 0] * sx, oy + _coords[order[0], 1] * sy));
            CanvasMap.Children.Add(poly);
        }

        private void RedrawAll()
        {
            if (_lastOrder != null) DrawRoute(_lastOrder);
            else DrawCities();
            DrawChart();
        }

        private (double sx, double sy, double ox, double oy) GetMapTransform()
        {
            double W = CanvasMap.ActualWidth;
            double H = CanvasMap.ActualHeight;
            const double margin = 30;
            return ((W - 2 * margin) / 1000.0, (H - 2 * margin) / 1000.0, margin, margin);
        }

        private void DrawChart()
        {
            CanvasChart.Children.Clear();
            if (CanvasChart.ActualWidth < 10 || CanvasChart.ActualHeight < 10 || _maxGenerations < 1) return;

            double W = CanvasChart.ActualWidth;
            double H = CanvasChart.ActualHeight;
            const double margin = 40;
            double plotW = W - 2 * margin;
            double plotH = H - 2 * margin;

            double minY = _history.Count == 0 ? 0 : _history.Min(h => h.BestLength);
            double maxY = _history.Count == 0 ? 1 : _history.Max(h => h.BestLength);
            if (maxY - minY < 1e-6) maxY = minY + 1;

            CanvasChart.Children.Add(new Line { X1 = margin, Y1 = H - margin, X2 = W - margin, Y2 = H - margin, Stroke = Brushes.Black, StrokeThickness = 1 });
            CanvasChart.Children.Add(new Line { X1 = margin, Y1 = margin, X2 = margin, Y2 = H - margin, Stroke = Brushes.Black, StrokeThickness = 1 });

            if (_history.Count > 0)
                AddText($"best = {_history.Last().BestLength:F2}", margin + 5, 5, Brushes.DarkGreen);

            AddText($"{maxY:F0}", 5, margin - 5, Brushes.Black);
            AddText($"{minY:F0}", 5, H - margin - 10, Brushes.Black);
            AddText("0", margin - 4, H - margin + 4, Brushes.Black);
            AddText($"{_maxGenerations}", W - margin - 25, H - margin + 4, Brushes.Black);

            if (_history.Count == 0) return;

            var bestLine = new Polyline { Stroke = Brushes.Green, StrokeThickness = 2 };
            foreach (var h in _history)
            {
                double x = margin + plotW * h.Generation / _maxGenerations;
                double y = H - margin - plotH * (h.BestLength - minY) / (maxY - minY);
                bestLine.Points.Add(new Point(x, y));
            }
            CanvasChart.Children.Add(bestLine);
        }

        private void AddText(string text, double x, double y, Brush color)
        {
            var tb = new TextBlock { Text = text, Foreground = color, FontSize = 11 };
            Canvas.SetLeft(tb, x);
            Canvas.SetTop(tb, y);
            CanvasChart.Children.Add(tb);
        }
    }
}