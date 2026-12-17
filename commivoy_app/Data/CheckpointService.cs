#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using commivoy;
using Microsoft.EntityFrameworkCore;

namespace commivoy_app.Data
{
    public record LoadedCheckpoint(
        SavedTask Meta,
        double[,] Coords,
        int[][] Population,
        double[] Fitness,
        List<GenerationInfo> History);

    public class CheckpointService
    {
        public void EnsureDatabaseCreated()
        {
            using var db = new AppDbContext();
            db.Database.EnsureCreated();
        }

        public async Task<List<string>> GetSavedTaskNamesAsync()
        {
            using var db = new AppDbContext();
            return await db.SavedTasks
                .AsNoTracking()
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => t.Name)
                .ToListAsync();
        }

        public async Task SaveCheckpointAsync(
            string name,
            double[,] coords,
            int[][] population,
            double[] fitness,
            List<GenerationInfo> history,
            int currentGeneration,
            int maxGenerations,
            double mutationProb,
            int masterSeed)
        {
            string trimmedName = name?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmedName))
                throw new ArgumentException("Введите имя задачи для сохранения.");

            using var db = new AppDbContext();
            await using var tx = await db.Database.BeginTransactionAsync();

            var existing = await db.SavedTasks.FirstOrDefaultAsync(t => t.Name == trimmedName);
            if (existing != null)
            {
                db.SavedTasks.Remove(existing);
                await db.SaveChangesAsync();
            }

            int citiesCount = coords.GetLength(0);

            var task = new SavedTask
            {
                Name = trimmedName,
                CreatedAt = DateTime.UtcNow,
                MaxGenerations = maxGenerations,
                CurrentGeneration = currentGeneration,
                MutationProb = mutationProb,
                MasterSeed = masterSeed
            };

            for (int i = 0; i < citiesCount; i++)
            {
                task.Cities.Add(new CityEntity
                {
                    CityIndex = i,
                    X = coords[i, 0],
                    Y = coords[i, 1]
                });
            }

            for (int i = 0; i < population.Length; i++)
            {
                var ind = new IndividualEntity
                {
                    IndividualIndex = i,
                    Fitness = fitness[i]
                };

                var route = population[i];
                for (int step = 0; step < route.Length; step++)
                {
                    ind.Genes.Add(new RouteGeneEntity
                    {
                        StepOrder = step,
                        CityIndex = route[step]
                    });
                }

                task.Individuals.Add(ind);
            }

            foreach (var h in history.GroupBy(x => x.Generation).Select(g => g.Last()))
            {
                task.History.Add(new GenerationHistoryEntity
                {
                    Generation = h.Generation,
                    BestLength = h.BestLength,
                    AvgLength = h.AvgLength
                });
            }

            db.SavedTasks.Add(task);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        public async Task<LoadedCheckpoint?> LoadCheckpointAsync(string name)
        {
            using var db = new AppDbContext();

            var task = await db.SavedTasks
                .AsNoTracking()
                .AsSplitQuery()
                .Include(t => t.Cities)
                .Include(t => t.History)
                .Include(t => t.Individuals)
                    .ThenInclude(i => i.Genes)
                .FirstOrDefaultAsync(t => t.Name == name);

            if (task == null)
                return null;

            var orderedCities = task.Cities.OrderBy(c => c.CityIndex).ToArray();
            var coords = new double[orderedCities.Length, 2];
            for (int i = 0; i < orderedCities.Length; i++)
            {
                coords[i, 0] = orderedCities[i].X;
                coords[i, 1] = orderedCities[i].Y;
            }

            var orderedInds = task.Individuals
                .OrderBy(i => i.IndividualIndex)
                .ToArray();

            var population = orderedInds
                .Select(ind => ind.Genes.OrderBy(g => g.StepOrder).Select(g => g.CityIndex).ToArray())
                .ToArray();

            var fitness = orderedInds
                .Select(ind => ind.Fitness)
                .ToArray();

            var history = task.History
                .OrderBy(h => h.Generation)
                .Select(h => new GenerationInfo
                {
                    Generation = h.Generation,
                    BestLength = h.BestLength,
                    AvgLength = h.AvgLength
                })
                .ToList();

            return new LoadedCheckpoint(task, coords, population, fitness, history);
        }

        public async Task DeleteCheckpointAsync(string name)
        {
            using var db = new AppDbContext();
            var task = await db.SavedTasks.FirstOrDefaultAsync(t => t.Name == name);
            if (task != null)
            {
                db.SavedTasks.Remove(task);
                await db.SaveChangesAsync();
            }
        }
    }
}