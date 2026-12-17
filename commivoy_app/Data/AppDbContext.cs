#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.EntityFrameworkCore;

namespace commivoy_app.Data
{
    public class SavedTask
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        public int MaxGenerations { get; set; }
        public int CurrentGeneration { get; set; }
        public double MutationProb { get; set; }
        public int MasterSeed { get; set; }

        public List<CityEntity> Cities { get; set; } = new();
        public List<IndividualEntity> Individuals { get; set; } = new();
        public List<GenerationHistoryEntity> History { get; set; } = new();
    }

    public class CityEntity
    {
        public int Id { get; set; }
        public int TaskId { get; set; }
        public SavedTask Task { get; set; } = null!;

        public int CityIndex { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
    }

    public class IndividualEntity
    {
        public int Id { get; set; }
        public int TaskId { get; set; }
        public SavedTask Task { get; set; } = null!;

        public int IndividualIndex { get; set; }
        public double Fitness { get; set; }

        public List<RouteGeneEntity> Genes { get; set; } = new();
    }

    public class RouteGeneEntity
    {
        public int Id { get; set; }
        public int IndividualId { get; set; }
        public IndividualEntity Individual { get; set; } = null!;

        public int StepOrder { get; set; }
        public int CityIndex { get; set; }
    }

    public class GenerationHistoryEntity
    {
        public int Id { get; set; }
        public int TaskId { get; set; }
        public SavedTask Task { get; set; } = null!;

        public int Generation { get; set; }
        public double BestLength { get; set; }
        public double AvgLength { get; set; }
    }

    public class AppDbContext : DbContext
    {
        public DbSet<SavedTask> SavedTasks => Set<SavedTask>();
        public DbSet<CityEntity> Cities => Set<CityEntity>();
        public DbSet<IndividualEntity> Individuals => Set<IndividualEntity>();
        public DbSet<RouteGeneEntity> RouteGenes => Set<RouteGeneEntity>();
        public DbSet<GenerationHistoryEntity> GenerationHistories => Set<GenerationHistoryEntity>();

        protected override void OnConfiguring(DbContextOptionsBuilder options)
        {
            string dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tsp_checkpoints.db");
            options.UseSqlite($"Data Source={dbPath}");
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SavedTask>()
                .HasIndex(t => t.Name)
                .IsUnique();

            modelBuilder.Entity<CityEntity>()
                .HasIndex(c => new { c.TaskId, c.CityIndex })
                .IsUnique();

            modelBuilder.Entity<CityEntity>()
                .HasOne(c => c.Task)
                .WithMany(t => t.Cities)
                .HasForeignKey(c => c.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<IndividualEntity>()
                .HasIndex(i => new { i.TaskId, i.IndividualIndex })
                .IsUnique();

            modelBuilder.Entity<IndividualEntity>()
                .HasOne(i => i.Task)
                .WithMany(t => t.Individuals)
                .HasForeignKey(i => i.TaskId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<RouteGeneEntity>()
                .HasIndex(g => new { g.IndividualId, g.StepOrder })
                .IsUnique();

            modelBuilder.Entity<RouteGeneEntity>()
                .HasOne(g => g.Individual)
                .WithMany(i => i.Genes)
                .HasForeignKey(g => g.IndividualId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<GenerationHistoryEntity>()
                .HasIndex(h => new { h.TaskId, h.Generation })
                .IsUnique();

            modelBuilder.Entity<GenerationHistoryEntity>()
                .HasOne(h => h.Task)
                .WithMany(t => t.History)
                .HasForeignKey(h => h.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
        }
    }
}