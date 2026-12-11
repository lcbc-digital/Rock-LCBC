<%@ Page Language="C#" MasterPageFile="Site.Master" AutoEventWireup="true" Inherits="Rock.Web.UI.RockPage" %>

<script runat="server">
    // keep code below to call base class init method

    /// <summary>
    /// Raises the <see cref="E:System.Web.UI.Control.Init" /> event.
    /// </summary>
    /// <param name="e">An <see cref="T:System.EventArgs" /> object that contains the event data.</param>
    protected override void OnPreRender( EventArgs e )
    {
        base.OnPreRender( e );

        var rockPage = this.Page as Rock.Web.UI.RockPage;
        if (rockPage != null)
        {
            var pageCache = Rock.Web.Cache.PageCache.Get( rockPage.PageId );
            if (pageCache != null )
            {
                if (pageCache.PageDisplayTitle == false || string.IsNullOrWhiteSpace( rockPage.PageTitle ) )
                {
                    secPageTitle.Visible = false;
                }
                else
                {
                    var headerImage = rockPage.GetAttributeValue( "HeaderImage" );
                    if ( string.IsNullOrWhiteSpace( headerImage ) )
                    {
                        secPageTitle.Attributes["class"] += " no-image";
                    }
                    else
                    {
                        secPageTitle.Attributes["class"] += " has-image";
                    }
                }
            }
        }
    }
</script>
<asp:Content ID="ctMain" ContentPlaceHolderID="main" runat="server">
    <section id="secPageTitle" class="page-header" role="banner" runat="server">
        <Rock:Lava ID="rlHeroImage" runat="server">
            {% assign heroImage = CurrentPage | Attribute:'HeaderImage','Object' %}
            {% assign heroVideo = CurrentPage | Attribute:'HeaderVideo','RawValue' %}
            
            {% if heroVideo != '' %}
                <video id="hero-video" autoplay loop muted playsinline class="hero-video" preload="auto">
                    <source src="{{ heroVideo }}" type="video/mp4">
                </video>
                <div class="hero-overlay"></div>
            {% else %}
                {% if heroImage != empty %}
                    {% assign photoUrl = heroImage.Guid | ImageUrl:'',true %}
                    {% assign width = heroImage.Width %}
                    <img
                        src="{{ photoUrl | Append:'&width=1100&aspect_ratio=1100:550&optimizer=image&disableoptimizations=true' }}"
                        srcset="{%- if width >= 550 -%}{{ photoUrl | Append:'&width=350&aspect_ratio=350:175&optimizer=image&disableoptimizations=true' }} 350w{%- endif -%}
                                {%- if width >= 1100 -%},{{ photoUrl | Append:'&width=750&aspect_ratio=750:375&optimizer=image&disableoptimizations=true' }} 750w{%- endif -%}
                                {%- if width >= 1445 -%},{{ photoUrl | Append:'&width=1100&aspect_ratio=1100:550&optimizer=image&disableoptimizations=true' }} 1100w{%- endif -%}
                                {%- if width >= 1680 -%},{{ photoUrl | Append:'&width=1500&aspect_ratio=1500:750&optimizer=image&disableoptimizations=true' }} 1500w{%- endif -%}
                                {%- if width >= 2048 -%},{{ photoUrl | Append:'&width=2200&aspect_ratio=2200:1100&optimizer=image&disableoptimizations=true' }} 2200w{%- endif -%}
                                {%- if width >= 3000 -%},{{ photoUrl | Append:'&width=3000&aspect_ratio=3000:1500&optimizer=image&disableoptimizations=true' }} 3000w{%- endif -%}"
                        sizes="100vw"
                        class="hero-image"
                        alt=""
                        {% if heroImage.Width != '' %}width="{{ heroImage.Width }}" height="{{ heroImage.Width | DividedBy:2,0 }}"{% endif %}
                        itemprop="image">
                    <div class="hero-overlay"></div>
                {% endif %}
            {% endif %}
        </Rock:Lava>
        <div class="container">
            <div class="row">
                <div class="col-md-12">
                    <h1 id="page-title" class="page-title"><Rock:PageTitle ID="PageTitle" runat="server" /></h1>
                    <Rock:PageDescription ID="PageDescription" runat="server" />
                </div>
            </div>
        </div>
    </section>

    <Rock:Zone Name="Feature" runat="server" />
    <main class="container">

        <!-- Ajax Error -->
        <div class="alert alert-danger ajax-error no-index" style="display:none">
            <p><strong>Error</strong></p>
            <span class="ajax-error-message"></span>
        </div>


        <div class="row g gx-lg-4">
            <div class="col-xs-12 col-md-3 order-2 order-md-1">
                <Rock:Zone Name="Sidebar 1" CssClass="pad-with-content" runat="server" />
            </div>
            <div class="col-xs-12 col-md-9 order-1 order-md-2">
                <Rock:Zone Name="Main" CssClass="pad-with-content" runat="server" />
            </div>
        </div>
    </main>
        <Rock:Zone Name="Section A" runat="server" />


        <div class="container">
            <div class="row">
                <div class="col-md-4">
                    <Rock:Zone Name="Section B" runat="server" />
                </div>
                <div class="col-md-4">
                    <Rock:Zone Name="Section C" runat="server" />
                </div>
                <div class="col-md-4">
                    <Rock:Zone Name="Section D" runat="server" />
                </div>
            </div>
        </div>
        
    <Rock:Zone Name="Footer" CssClass="zone-footer no-index" runat="server" />
</asp:Content>
