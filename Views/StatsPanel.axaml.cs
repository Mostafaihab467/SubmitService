using Avalonia.Controls;
using submitServWinCASH.Services;

namespace submitServWinCASH.Views
{
    /// <summary>
    /// Submission statistics panel (Total / Accepted(success) / Rejected / Failed / Rate).
    /// One instance is used per worker (Billing and EReceipt_Logs).
    /// </summary>
    public partial class StatsPanel : UserControl
    {
        public StatsPanel()
        {
            InitializeComponent();
        }

        public string Title
        {
            get => txt_StatsTitle.Text;
            set => txt_StatsTitle.Text = value;
        }

        public void Update(StatsSnapshot s)
        {
            txt_TotalCount.Text = s.Total.ToString();
            txt_AcceptedCount.Text = s.Accepted.ToString();
            txt_RejectedCount.Text = s.Rejected.ToString();
            txt_FailedCount.Text = s.Failed.ToString();
            txt_Rate.Text = s.Rate.ToString("F2");
        }
    }
}
