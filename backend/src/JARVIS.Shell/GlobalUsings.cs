// Disambiguate WPF vs WinForms types (UseWPF=true + UseWindowsForms=true)
global using Application  = System.Windows.Application;
global using Color        = System.Windows.Media.Color;
global using Brushes      = System.Windows.Media.Brushes;
global using Button       = System.Windows.Controls.Button;
global using KeyEventArgs = System.Windows.Input.KeyEventArgs;
