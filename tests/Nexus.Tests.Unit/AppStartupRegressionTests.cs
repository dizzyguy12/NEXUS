namespace Nexus.Tests.Unit;

using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Extensions.DependencyInjection;
using Nexus.App;
using Nexus.App.ViewModels;
using Nexus.App.Views;
using Xunit;

public sealed class AppStartupRegressionTests
{
    [Fact]
    public void Search_preview_text_remains_display_only_and_notifies_when_updated()
    {
        var property = typeof(SearchViewModel).GetProperty(nameof(SearchViewModel.PreviewText));

        Assert.NotNull(property);
        Assert.NotNull(property.GetMethod);
        Assert.True(property.GetMethod.IsPublic);
        Assert.False(property.SetMethod?.IsPublic ?? false);

        var viewModel = (SearchViewModel)RuntimeHelpers.GetUninitializedObject(typeof(SearchViewModel));
        var raised = false;
        ((INotifyPropertyChanged)viewModel).PropertyChanged += (_, args) =>
        {
            raised |= args.PropertyName == nameof(SearchViewModel.PreviewText);
        };

        property.SetMethod?.Invoke(viewModel, ["Indexed preview text"]);

        Assert.Equal("Indexed preview text", viewModel.PreviewText);
        Assert.True(raised);
    }

    [Fact]
    public void Result_preview_binds_read_only_preview_text_one_way()
    {
        RunOnSta(() =>
        {
            var app = EnsureNexusApplicationResources();

            Assert.IsType<Style>(app.FindResource("Nexus.RadioButton"));

            var preview = new ResultPreview();
            var textBox = FindDescendant<TextBox>(preview);

            Assert.NotNull(textBox);
            Assert.True(textBox.IsReadOnly);

            var binding = BindingOperations.GetBinding(textBox, TextBox.TextProperty);

            Assert.NotNull(binding);
            Assert.Equal("PreviewText", binding.Path.Path);
            Assert.Equal(BindingMode.OneWay, binding.Mode);
        });
    }

    [Fact]
    public async Task App_disposes_service_provider_using_async_path()
    {
        var provider = new ServiceCollection()
            .AddSingleton<AsyncOnlyService>()
            .BuildServiceProvider();
        var service = provider.GetRequiredService<AsyncOnlyService>();

        await App.DisposeServiceProviderAsync(provider);

        Assert.True(service.DisposedAsync);
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "The WPF test thread did not finish.");

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static T? FindDescendant<T>(DependencyObject parent)
        where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent))
        {
            if (child is T match)
            {
                return match;
            }

            if (child is DependencyObject dependencyObject
                && FindDescendant<T>(dependencyObject) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static App EnsureNexusApplicationResources()
    {
        if (Application.Current is App app)
        {
            return app;
        }

        if (Application.Current is not null)
        {
            throw new InvalidOperationException("A non-NEXUS WPF application already owns the test AppDomain.");
        }

        app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        return app;
    }

    private sealed class AsyncOnlyService : IAsyncDisposable
    {
        public bool DisposedAsync { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposedAsync = true;
            return ValueTask.CompletedTask;
        }
    }
}
