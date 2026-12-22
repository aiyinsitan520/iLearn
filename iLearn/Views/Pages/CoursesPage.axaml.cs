using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using iLearn.ViewModels.Pages;

namespace iLearn.Views.Pages;

public partial class CoursesPage : UserControl
{
    public CoursesPage()
    {
        InitializeComponent();
    }

    public CoursesPage(CoursesViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
    }

    private void ResizeCourseGrid(object? sender, SizeChangedEventArgs e)
    {
        if (sender is UniformGrid grid)
            grid.Columns = Math.Max(1, (int)(e.NewSize.Width / 276));
    }
}
