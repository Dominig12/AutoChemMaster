using System.Windows;
using System.Windows.Controls;
using AutoChemMaster.Chemistry;
using BmTools;
namespace AutoChemMaster.Desktop;
public sealed class ConnectionWindow : Window
{
    public ConnectionWindow(AppState state)
    {
        Title="InterceptorTGUI";Width=550;SizeToContent=SizeToContent.Height;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var panel=new StackPanel{Margin=new Thickness(16)};Content=panel;
        var origin=new TextBox{Text="http://127.0.0.1:5000"};var read=new PasswordBox{Margin=new Thickness(3)};var action=new PasswordBox{Margin=new Thickness(3)};
        try{origin.Text=state.Connection?.Origin??origin.Text;}catch{}
        void Field(string text,Control c){panel.Children.Add(new TextBlock{Text=text});panel.Children.Add(c);}
        Field("Адрес",origin);Field("Ключ чтения",read);Field("Ключ действий (необязательно)",action);
        void Save(ConnectionSettings s){state.SaveConnection(s);DialogResult=true;}
        void Button(string text,Action f){var b=new Button{Content=text};b.Click+=(_,_)=>{try{f();}catch(Exception e){MessageBox.Show(this,e.Message);}};panel.Children.Add(b);}
        Button("Сохранить",()=>Save(new(origin.Text,read.Password,action.Password)));
        Button("Импорт профиля BM Tools",()=>{var p=BmToolsProfile.Load();Save(new(p.BaseAddress,p.ReadKey,p.ActionKey));});
    }
}